using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>The execution side of `transaction` (Phase 3, proposal 3):
/// preconditions via the verify machinery, a write-ahead journal
/// marker, exactly one dispatch of the operation through the normal
/// desktop switch, and postconditions as the arbiter of the outcome.
/// The contract's promises, in order:
///
///   1. If the journal already shows this operationId may have taken
///      effect, nothing runs (DUPLICATE_OPERATION) — checked again
///      here, inside the desktop gate, so two concurrent submissions
///      cannot both slip past the request-level check.
///   2. If the preconditions do not hold, nothing runs
///      (TXN_PRECONDITION_FAILED / _UNKNOWN, both pre-execution: the
///      same operationId may be corrected and resent).
///   3. Before the operation is dispatched, a TXN_STARTED entry
///      (result unknown, executed) is appended to the journal. If the
///      process dies mid-transaction, that marker is what a later
///      resubmission collides with — the outcome stays honestly
///      unknown instead of being silently re-executed. A concluding
///      pre-execution error entry supersedes the marker (see
///      JournalCore.FindBlocker), so an operation refused before any
///      input ran remains retryable.
///   4. The operation runs once. A failure the journal classifies as
///      pre-execution is rethrown (nothing ran); any other failure —
///      including a `step` that returns its failure embedded in data —
///      means the effect may be on screen, and only the
///      postconditions may judge it.
///   5. Postconditions pass → confirmed; fail → postcondition-failed;
///      unknown or unobservable → outcome-unknown. No state ever
///      retries the operation.</summary>
internal static class TransactionOps
{
    public static JsonObject Execute(JsonObject req)
    {
        var (parsed, err) = TransactionCore.Parse(req);
        if (err != null) throw new AgentError("BAD_ARGUMENT", err, "capabilities --command transaction");
        var p = parsed!;

        // (1) idempotency, re-checked under the desktop gate.
        if (JournalOps.FindBlocker(p.OperationId) is { } prior)
            throw new AgentError("DUPLICATE_OPERATION",
                $"operationId '{p.OperationId}' already ran: seq {prior.Seq} at {prior.Ts}, action '{prior.Action}', result '{prior.Result}'; it was NOT executed again",
                "journal --operation <id> shows the recorded result; use a new operationId only for a genuinely new operation",
                JournalCore.ToJson(prior));

        // Target: an explicit window selector wins; a link ref supplies
        // its capture window otherwise; the foreground is the fallback
        // (the same resolution order as verify).
        RefCore.Entry? targetEntry = null;
        if (p.TargetRef != null)
        {
            targetEntry = RefOps.ResolveActive(p.TargetRef);
            if (targetEntry.Kind != RefCore.Kind.Link)
                throw new AgentError("REF_KIND",
                    $"targetRef '{p.TargetRef}' holds a value, not a link; a transaction target must be a link ref (its window anchors the verify phases)",
                    "store the target with links --refs, or pass an explicit window selector");
        }
        IntPtr hwnd;
        if (p.Window != null) hwnd = new IntPtr(DesktopOps.ResolveWindow(p.Window).Hwnd);
        else if (targetEntry is { WindowHwnd: > 0 }) hwnd = new IntPtr(targetEntry.WindowHwnd);
        else
        {
            hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) throw new InvalidOperationException("no foreground window");
        }

        // Build and validate BOTH verify phases up front (refs resolved
        // now): a malformed postcondition must surface before anything
        // executes, never after.
        JsonObject? preReq = p.Preconditions != null ? BuildVerifyReq(p.Preconditions, p.PreTimeoutMs, p.ReceiptFull) : null;
        JsonObject? postReq = p.Postconditions != null ? BuildVerifyReq(p.Postconditions, p.PostTimeoutMs, p.ReceiptFull) : null;
        if (preReq != null) ValidatePhase(preReq, "preconditions");
        if (postReq != null) ValidatePhase(postReq, "postconditions");

        // (2) preconditions.
        JsonObject? preSummary = null;
        string? preEvidence = null;
        if (preReq != null)
        {
            var preData = VerifyOps.VerifyPinned(hwnd, preReq);
            preSummary = TransactionCore.SummarizePhase(preData, p.ReceiptFull);
            preEvidence = Str(preData["evidenceId"]);
            var verdict = VerdictOf(preData);
            if (verdict != VerifyCore.Verdict.Pass)
            {
                string code = TransactionCore.PreconditionCode(verdict);
                var detail = new JsonObject
                {
                    ["state"] = verdict == VerifyCore.Verdict.Fail ? "precondition-failed" : "precondition-unknown",
                    ["operationId"] = p.OperationId,
                    ["retryAllowed"] = true,
                    ["preconditions"] = preSummary,
                };
                throw new AgentError(code,
                    $"transaction '{p.OperationId}' not executed: preconditions verdict is '{VerifyCore.Name(verdict)}' — the operation was NOT run",
                    "fix the state (or the checks), then resend with the SAME operationId: nothing ran, so the retry cannot duplicate",
                    detail);
            }
        }

        // The operation's own focus binding is a pre-execution property
        // too (the request-level HwndBindGate sees the transaction, not
        // the nested operation), so it is checked before the marker.
        if (p.Operation["hwnd"] is JsonValue hv && hv.TryGetValue<long>(out var wantHwnd))
        {
            long fg = NativeMethods.GetForegroundWindow().ToInt64();
            if (fg != wantHwnd)
            {
                var (_, _, proc, title) = DesktopOps.ForegroundInfo();
                throw new AgentError("WINDOW_NOT_FOREGROUND",
                    $"focus binding: foreground is hwnd {fg} ({proc} \"{title}\"), not the bound hwnd {wantHwnd}; the transaction operation was NOT sent",
                    "focus the bound window first, then resend with the same operationId");
            }
        }

        // (3) write-ahead marker.
        string target = JournalCore.DeriveTarget(req, null);
        long startedSeq = JournalOps.RecordTransactionStarted(
            p.OperationId, target, p.OperationAction, preEvidence, p.TargetRef);

        // (4) execute exactly once.
        JsonNode? opData = null;
        string? opCode = null, opError = null;
        var opOutcome = TransactionCore.OpOutcome.Succeeded;
        try
        {
            opData = Server.DispatchDesktop(p.OperationAction, p.Operation);
            // `step` reports a failed inner sequence inside its data
            // instead of throwing: that is an operation failure whose
            // steps may well have executed.
            if (p.OperationAction == "step" && opData is JsonObject sd && sd["error"] != null)
            {
                opOutcome = TransactionCore.OpOutcome.PossiblyExecuted;
                opCode = Str(sd["code"]);
                opError = sd["error"] is JsonValue ev && ev.TryGetValue<string>(out var es) ? es : sd["error"]!.ToJsonString();
            }
        }
        catch (Exception ex)
        {
            string? code = (ex as AgentError)?.Code;
            var (_, executed) = JournalCore.ClassifyFailure(code, ex.Message);
            if (!executed)
            {
                // Nothing ran: refuse in the operation's own terms. A
                // coded error keeps its code (classification keys on
                // it); an uncoded one is rethrown untouched because
                // classification reads its message prefix.
                if (ex is AgentError ae)
                    throw new AgentError(ae.Code,
                        $"transaction operation was not executed: {ae.Message}", ae.Hint, ae.Detail);
                throw;
            }
            opOutcome = TransactionCore.OpOutcome.PossiblyExecuted;
            opCode = code;
            opError = ex.Message;
        }

        var opSummary = new JsonObject { ["action"] = p.OperationAction, ["ok"] = opOutcome == TransactionCore.OpOutcome.Succeeded };
        if (opCode != null) opSummary["code"] = opCode;
        if (opError != null) opSummary["error"] = JournalCore.Truncate(opError, 300);
        if (opOutcome == TransactionCore.OpOutcome.Succeeded && opData is JsonObject od && od["elapsedMs"] != null)
            opSummary["elapsedMs"] = od["elapsedMs"]!.DeepClone();

        // (5) postconditions arbitrate.
        JsonObject? postSummary = null;
        string? postEvidence = null;
        VerifyCore.Verdict? postVerdict = null;
        bool postThrew = false;
        if (postReq != null)
        {
            try
            {
                var postData = VerifyOps.VerifyPinned(hwnd, postReq);
                postSummary = TransactionCore.SummarizePhase(postData, p.ReceiptFull);
                postEvidence = Str(postData["evidenceId"]);
                postVerdict = VerdictOf(postData);
            }
            catch { postThrew = true; /* unobservable outcome: unknown, never a guess */ }
        }

        var (state, confirmedBy) = TransactionCore.Decide(
            opOutcome, p.Postconditions != null, postVerdict, postThrew);
        return TransactionCore.BuildReceipt(p, state, confirmedBy, preSummary,
            opSummary, postSummary, postEvidence ?? preEvidence, startedSeq);
    }

    private static JsonObject BuildVerifyReq(JsonArray checks, int timeoutMs, bool full)
    {
        var o = new JsonObject
        {
            ["checks"] = checks.DeepClone(),
            ["detail"] = full ? "L1" : "L0",
            ["timeoutMs"] = timeoutMs,
        };
        RefOps.ResolveCheckRefs(o);
        return o;
    }

    private static void ValidatePhase(JsonObject verifyReq, string phase)
    {
        var (_, err) = VerifyCore.Parse(verifyReq);
        if (err != null)
            throw new AgentError("BAD_ARGUMENT", $"transaction {phase}: {err}", "capabilities --command verify");
    }

    private static VerifyCore.Verdict VerdictOf(JsonObject data) =>
        data["verdict"] is JsonValue v && v.TryGetValue<string>(out var s)
            ? s switch
            {
                "pass" => VerifyCore.Verdict.Pass,
                "fail" => VerifyCore.Verdict.Fail,
                _ => VerifyCore.Verdict.Unknown,
            }
            : VerifyCore.Verdict.Unknown;

    private static string? Str(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
