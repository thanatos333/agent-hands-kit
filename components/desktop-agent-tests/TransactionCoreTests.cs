using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>TransactionCore tests: the contract's envelope validation,
/// the outcome arbitration matrix, receipt shaping (staged disclosure
/// of phase details), and the journal-side semantics the contract
/// relies on (state classification, the TXN_STARTED write-ahead rule
/// in FindBlocker, pre-execution classification of the refusal
/// codes). No desktop, no files: verify responses and journal entries
/// are hand-built.</summary>
internal static class TransactionCoreTests
{
    private static JsonObject Req(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JournalCore.Entry E(long seq, string action, string? op, string result,
        bool executed = true, string? code = null) =>
        new(seq, "2026-12-20T10:00:00.000+09:00", action, op, "", result, code, executed, null, null, null);

    private static string? PErr(string json) => TransactionCore.Parse(Req(json)).Item2;

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static bool B(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static long L(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : -1;

    internal static void Run(Action<string, bool> check)
    {
        // --- Parse: the happy paths
        var (p1, e1) = TransactionCore.Parse(Req(
            """{"operationId":"op-1","operation":{"action":"click","element":"e5"}}"""));
        check("txn parse minimal ok", e1 == null && p1 != null && p1.OperationId == "op-1" &&
            p1.OperationAction == "click" && p1.Preconditions == null && p1.Postconditions == null);
        check("txn parse defaults: pre 0 / post 3000 / compact",
            p1 != null && p1.PreTimeoutMs == 0 && p1.PostTimeoutMs == TransactionCore.DefaultPostTimeoutMs && !p1.ReceiptFull);

        var (p2, e2) = TransactionCore.Parse(Req(
            """{"operationId":"post-9","window":"C0 Mock","targetRef":"r7","preconditions":[{"id":"a","kind":"document-name","contains":"Mock"}],"preTimeoutMs":500,"operation":{"action":"step","steps":[{"do":"click","element":"e5"}]},"postconditions":[{"id":"b","kind":"count","name":"item","count":{"eq":3}}],"postTimeoutMs":9000,"receipt":"full","owner":"tester"}"""));
        check("txn parse full ok", e2 == null && p2 != null && p2.Window == "C0 Mock" && p2.TargetRef == "r7" &&
            p2.Preconditions!.Count == 1 && p2.Postconditions!.Count == 1 && p2.PreTimeoutMs == 500 &&
            p2.PostTimeoutMs == 9000 && p2.ReceiptFull);

        var (p3, _) = TransactionCore.Parse(Req(
            """{"operationId":"op-2","preconditions":[],"operation":{"action":"click","element":"e5"}}"""));
        check("txn parse empty preconditions array = absent", p3 != null && p3.Preconditions == null);

        // --- Parse: refusals
        check("txn parse missing operationId refused", PErr("""{"operation":{"action":"click"}}""")?.Contains("operationId") == true);
        var longIdReq = new JsonObject
        {
            ["operationId"] = new string('x', 65),
            ["operation"] = new JsonObject { ["action"] = "click" },
        };
        check("txn parse overlong operationId refused", TransactionCore.Parse(longIdReq).Item2 != null);
        check("txn parse missing operation refused", PErr("""{"operationId":"op"}""")?.Contains("operation") == true);
        check("txn parse operation without action refused", PErr("""{"operationId":"op","operation":{"element":"e5"}}""")?.Contains("action") == true);
        check("txn parse nested transaction refused", PErr("""{"operationId":"op","operation":{"action":"transaction"}}""")?.Contains("transaction") == true);
        check("txn parse journal as operation refused", PErr("""{"operationId":"op","operation":{"action":"journal"}}""") != null);
        check("txn parse goal-run as operation refused", PErr("""{"operationId":"op","operation":{"action":"goal-run"}}""") != null);
        check("txn parse program as operation refused", PErr("""{"operationId":"op","operation":{"action":"program"}}""") != null);
        check("txn parse ping as operation refused", PErr("""{"operationId":"op","operation":{"action":"ping"}}""") != null);
        check("txn parse operation with own operationId refused",
            PErr("""{"operationId":"op","operation":{"action":"click","operationId":"inner"}}""")?.Contains("operationId") == true);
        check("txn parse operation with capture refused",
            PErr("""{"operationId":"op","operation":{"action":"screenshot","capture":{}}}""")?.Contains("capture") == true);
        check("txn parse unknown top key refused", PErr("""{"operationId":"op","operation":{"action":"click"},"bogus":1}""")?.Contains("bogus") == true);
        check("txn parse bad receipt refused", PErr("""{"operationId":"op","operation":{"action":"click"},"receipt":"verbose"}""")?.Contains("receipt") == true);
        check("txn parse preTimeoutMs over max refused", PErr("""{"operationId":"op","operation":{"action":"click"},"preTimeoutMs":10001}""") != null);
        check("txn parse postTimeoutMs negative refused", PErr("""{"operationId":"op","operation":{"action":"click"},"postTimeoutMs":-1}""") != null);
        check("txn parse preconditions not an array refused", PErr("""{"operationId":"op","operation":{"action":"click"},"preconditions":{}}""") != null);
        var manyChecks = new JsonArray();
        for (int i = 1; i <= 17; i++) manyChecks.Add(new JsonObject { ["id"] = "c" + i });
        var manyReq = new JsonObject
        {
            ["operationId"] = "op",
            ["operation"] = new JsonObject { ["action"] = "click" },
            ["preconditions"] = manyChecks,
        };
        check("txn parse preconditions over 16 refused", TransactionCore.Parse(manyReq).Item2 != null);
        check("txn parse preconditions non-object refused", PErr("""{"operationId":"op","operation":{"action":"click"},"preconditions":[1]}""") != null);

        // --- Precondition codes
        check("txn precondition code fail", TransactionCore.PreconditionCode(VerifyCore.Verdict.Fail) == "TXN_PRECONDITION_FAILED");
        check("txn precondition code unknown", TransactionCore.PreconditionCode(VerifyCore.Verdict.Unknown) == "TXN_PRECONDITION_UNKNOWN");

        // --- Decide: the arbitration matrix
        var S = TransactionCore.OpOutcome.Succeeded;
        var X = TransactionCore.OpOutcome.PossiblyExecuted;
        var Pass = VerifyCore.Verdict.Pass;
        var Fail = VerifyCore.Verdict.Fail;
        var Unk = VerifyCore.Verdict.Unknown;
        check("txn decide no post + success = confirmed by operation",
            TransactionCore.Decide(S, false, null, false) == (TransactionCore.State.Confirmed, "operation"));
        check("txn decide no post + possibly executed = outcome-unknown",
            TransactionCore.Decide(X, false, null, false) == (TransactionCore.State.OutcomeUnknown, null));
        check("txn decide post pass confirms a clean operation",
            TransactionCore.Decide(S, true, Pass, false) == (TransactionCore.State.Confirmed, "postconditions"));
        check("txn decide post pass confirms an errored operation",
            TransactionCore.Decide(X, true, Pass, false) == (TransactionCore.State.Confirmed, "postconditions"));
        check("txn decide post fail = postcondition-failed (clean op)",
            TransactionCore.Decide(S, true, Fail, false) == (TransactionCore.State.PostconditionFailed, null));
        check("txn decide post fail = postcondition-failed (errored op)",
            TransactionCore.Decide(X, true, Fail, false) == (TransactionCore.State.PostconditionFailed, null));
        check("txn decide post unknown = outcome-unknown",
            TransactionCore.Decide(S, true, Unk, false) == (TransactionCore.State.OutcomeUnknown, null) &&
            TransactionCore.Decide(X, true, Unk, false) == (TransactionCore.State.OutcomeUnknown, null));
        check("txn decide post evaluation threw = outcome-unknown",
            TransactionCore.Decide(S, true, null, true) == (TransactionCore.State.OutcomeUnknown, null) &&
            TransactionCore.Decide(X, true, Pass, true) == (TransactionCore.State.OutcomeUnknown, null));

        // --- SummarizePhase: staged disclosure of phase detail
        var passData = Req("""{"verdict":"pass","checks":{"a":"pass"},"evidenceId":"v3","details":{"a":{"verdict":"pass","reason":"ok"}}}""");
        var failData = Req("""{"verdict":"fail","checks":{"a":"fail"},"evidenceId":"v4","timedOut":true,"details":{"a":{"verdict":"fail","reason":"no"}}}""");
        var sp = TransactionCore.SummarizePhase(passData, full: false);
        check("txn phase summary pass compact hides details",
            sp["details"] == null && Str(sp["verdict"]) == "pass" && Str(sp["evidenceId"]) == "v3");
        var spf = TransactionCore.SummarizePhase(passData, full: true);
        check("txn phase summary pass full shows details", spf["details"] != null);
        var sf = TransactionCore.SummarizePhase(failData, full: false);
        check("txn phase summary non-pass always shows details",
            sf["details"] != null && sf["timedOut"] != null && Str(sf["verdict"]) == "fail");

        // --- BuildReceipt
        var (pp, _) = TransactionCore.Parse(Req(
            """{"operationId":"op-7","targetRef":"r2","operation":{"action":"click","element":"e5"}}"""));
        var receipt = TransactionCore.BuildReceipt(pp!, TransactionCore.State.OutcomeUnknown, null,
            null, new JsonObject { ["action"] = "click", ["ok"] = false }, null, "v9", 42);
        check("txn receipt outcome-unknown shape",
            Str(receipt["state"]) == "outcome-unknown" && !B(receipt["retryAllowed"]) &&
            Str(receipt["operationId"]) == "op-7" && Str(receipt["targetRef"]) == "r2" &&
            Str(receipt["evidenceId"]) == "v9" && L(receipt["startedSeq"]) == 42 &&
            receipt["confirmedBy"] == null && Str(receipt["note"])?.Contains("Do not resend") == true);
        var receipt2 = TransactionCore.BuildReceipt(pp!, TransactionCore.State.Confirmed, "postconditions",
            null, new JsonObject { ["action"] = "click", ["ok"] = true },
            TransactionCore.SummarizePhase(passData, false), null, 43);
        check("txn receipt confirmed shape",
            Str(receipt2["state"]) == "confirmed" && Str(receipt2["confirmedBy"]) == "postconditions" &&
            receipt2["postconditions"] != null && receipt2["evidenceId"] == null);

        // --- Journal classification of transaction outcomes
        check("journal classifies txn confirmed as ok + evidence",
            JournalCore.ClassifySuccess("transaction", Req("""{"state":"confirmed","evidenceId":"v5"}""")) == ("ok", "v5"));
        check("journal classifies txn postcondition-failed as fail",
            JournalCore.ClassifySuccess("transaction", Req("""{"state":"postcondition-failed"}""")).Item1 == "fail");
        check("journal classifies txn outcome-unknown as unknown",
            JournalCore.ClassifySuccess("transaction", Req("""{"state":"outcome-unknown"}""")).Item1 == "unknown");
        check("journal classifies txn refusal codes as pre-execution",
            JournalCore.ClassifyFailure("TXN_PRECONDITION_FAILED", "no") == ("error", false) &&
            JournalCore.ClassifyFailure("TXN_PRECONDITION_UNKNOWN", "no") == ("error", false));

        // --- FindBlocker: the write-ahead rule
        var started = E(10, "transaction", "tx", "unknown", code: "TXN_STARTED");
        var finalOk = E(11, "transaction", "tx", "ok");
        var rejected = E(11, "transaction", "tx", "error", executed: false, code: "BAD_ARGUMENT");
        var dupRefusal = E(11, "transaction", "tx", "error", executed: false, code: "DUPLICATE_OPERATION");
        check("blocker: lone started marker blocks (crash case)",
            JournalCore.FindBlocker(new[] { started }, "tx")?.Seq == 10);
        check("blocker: conclusive entry wins over the marker",
            JournalCore.FindBlocker(new[] { started, finalOk }, "tx")?.Seq == 11);
        check("blocker: concluding pre-execution error supersedes the marker",
            JournalCore.FindBlocker(new[] { started, rejected }, "tx") == null);
        check("blocker: a duplicate refusal does NOT supersede the marker",
            JournalCore.FindBlocker(new[] { started, dupRefusal }, "tx")?.Seq == 10);
        var started2 = E(12, "transaction", "tx", "unknown", code: "TXN_STARTED");
        check("blocker: retried attempt that crashed blocks on its own marker",
            JournalCore.FindBlocker(new[] { started, rejected, started2 }, "tx")?.Seq == 12);
        check("blocker: retry that succeeded blocks on the success",
            JournalCore.FindBlocker(new[] { started, rejected, started2, E(13, "transaction", "tx", "ok") }, "tx")?.Seq == 13);
        check("blocker: unrelated operationId untouched",
            JournalCore.FindBlocker(new[] { started }, "other") == null);

        // --- DeriveTarget: payload-free transaction label
        var treq = Req("""{"action":"transaction","operationId":"tx","window":"C0 Mock","targetRef":"r7","operation":{"action":"click","element":"e5","text":"secret body"}}""");
        string target = JournalCore.DeriveTarget(treq, null);
        check("txn target label carries op + ref + window, never payloads",
            target.Contains("op:click") && target.Contains("ref:r7") && target.Contains("win:C0 Mock") &&
            !target.Contains("secret") && !target.Contains("tx"));
    }
}
