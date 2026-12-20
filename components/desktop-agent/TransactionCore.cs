using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Phase 3, proposal 3 ("transaction"): the pure logic of the
/// verified single-execution contract. A transaction runs ONE effectful
/// operation as an agreement: check the preconditions (verify), execute
/// exactly once, then let the postconditions (verify) arbitrate what
/// the outcome IS. The state vocabulary is deliberately small:
///
///   confirmed            the effect is confirmed (by the postconditions,
///                        or by the operation itself when none were given)
///   postcondition-failed the operation ran, but the postconditions
///                        definitively do not hold; it is NOT retried
///   outcome-unknown      the operation may have taken effect and the
///                        postconditions could not settle it; retry is
///                        forbidden — a reader of the journal decides
///
/// Precondition refusal is not a state but an error (TXN_PRECONDITION_*,
/// a pre-execution code in the journal's classification): nothing ran,
/// so the same operationId may be corrected and retried. Execution and
/// UIA live in TransactionOps; everything here is offline and
/// unit-tested.</summary>
internal static class TransactionCore
{
    public const int DefaultPostTimeoutMs = 3000;
    public const int MaxTimeoutMs = 10000;
    public const int MaxChecks = 16;

    public enum State { Confirmed, PostconditionFailed, OutcomeUnknown }
    public static string Name(State s) => s switch
    {
        State.Confirmed => "confirmed",
        State.PostconditionFailed => "postcondition-failed",
        _ => "outcome-unknown",
    };

    /// <summary>How the operation itself ended. PossiblyExecuted covers
    /// both "returned an embedded failure" (step) and "threw an error
    /// the journal classifies as may-have-executed": in both cases the
    /// effect may be on screen, so only the postconditions may judge.</summary>
    public enum OpOutcome { Succeeded, PossiblyExecuted }

    public sealed record Parsed(string OperationId, string? Window, string? TargetRef,
        JsonArray? Preconditions, int PreTimeoutMs, JsonObject Operation, string OperationAction,
        JsonArray? Postconditions, int PostTimeoutMs, bool ReceiptFull);

    /// <summary>Actions that can never be a transaction's operation:
    /// meta/plumbing (no desktop effect to confirm), the journal itself,
    /// async handle-returners whose effect lands outside the contract,
    /// and transaction (no nesting). Anything else dispatches through
    /// the normal desktop switch.</summary>
    public static readonly HashSet<string> DeniedOperations = new(StringComparer.Ordinal)
    {
        "transaction", "journal", "events",
        "ping", "status", "idle", "stop-server",
        "lease-acquire", "lease-release", "lease-status",
        "goal-run", "goal-status", "goal-cancel", "program",
    };

    private static readonly HashSet<string> TopKeys = new(StringComparer.Ordinal)
    {
        "action", "operationId", "window", "targetRef",
        "preconditions", "preTimeoutMs", "operation",
        "postconditions", "postTimeoutMs", "receipt", "owner",
    };

    public static (Parsed?, string?) Parse(JsonObject req)
    {
        foreach (var kv in req)
            if (!TopKeys.Contains(kv.Key))
                return (null, $"unknown key '{kv.Key}' in transaction request");

        if (req["operationId"] is not JsonValue ov || !ov.TryGetValue<string>(out var operationId) ||
            operationId.Length is 0 or > 64)
            return (null, "transaction needs an 'operationId' (string, 1..64 chars): it is the idempotency key the journal guards");

        string? window = null;
        if (req["window"] != null)
        {
            if (req["window"] is not JsonValue wv || !wv.TryGetValue<string>(out window) || window.Length == 0)
                return (null, "window must be a non-empty string selector");
        }
        string? targetRef = null;
        if (req["targetRef"] != null)
        {
            if (req["targetRef"] is not JsonValue rv || !rv.TryGetValue<string>(out targetRef) || targetRef.Length == 0)
                return (null, "targetRef must be a non-empty string (a link ref stored by links --refs)");
        }

        var (pre, preErr) = ParseChecks(req, "preconditions");
        if (preErr != null) return (null, preErr);
        var (post, postErr) = ParseChecks(req, "postconditions");
        if (postErr != null) return (null, postErr);

        var (preTimeout, ptErr) = ParseTimeout(req, "preTimeoutMs", 0);
        if (ptErr != null) return (null, ptErr);
        var (postTimeout, poErr) = ParseTimeout(req, "postTimeoutMs", DefaultPostTimeoutMs);
        if (poErr != null) return (null, poErr);

        bool full = false;
        if (req["receipt"] != null)
        {
            if (req["receipt"] is not JsonValue rcv || !rcv.TryGetValue<string>(out var rc) || rc is not ("compact" or "full"))
                return (null, "receipt must be \"compact\" or \"full\"");
            full = rc == "full";
        }

        if (req["operation"] is not JsonObject op)
            return (null, "transaction needs an 'operation' object (a full request body for the one action to execute)");
        if (op["action"] is not JsonValue av || !av.TryGetValue<string>(out var opAction) || opAction.Length == 0)
            return (null, "operation needs an 'action' string");
        if (DeniedOperations.Contains(opAction))
            return (null, $"operation action '{opAction}' cannot run inside a transaction (meta/plumbing, an async handle, or transaction itself); run it as its own call");
        if (op.ContainsKey("operationId"))
            return (null, "operation must not carry its own operationId; the transaction's operationId covers the whole contract");
        if (op.ContainsKey("capture"))
            return (null, "capture is not supported inside a transaction operation (v1); take a separate screenshot");

        return (new Parsed(operationId, window, targetRef,
            pre, preTimeout, (JsonObject)op.DeepClone(), opAction,
            post, postTimeout, full), null);
    }

    private static (JsonArray?, string?) ParseChecks(JsonObject req, string key)
    {
        if (req[key] == null) return (null, null);
        if (req[key] is not JsonArray arr) return (null, $"{key} must be an array of verify checks");
        if (arr.Count == 0) return (null, null); // an empty phase is no phase
        if (arr.Count > MaxChecks) return (null, $"{key} must contain at most {MaxChecks} checks");
        foreach (var n in arr)
            if (n is not JsonObject) return (null, $"each entry of {key} must be a check object");
        return ((JsonArray)arr.DeepClone(), null);
    }

    private static (int, string?) ParseTimeout(JsonObject req, string key, int fallback)
    {
        if (req[key] == null) return (fallback, null);
        if (req[key] is not JsonValue tv || !tv.TryGetValue<int>(out var ms))
            return (0, $"{key} must be an integer");
        if (ms < 0 || ms > MaxTimeoutMs) return (0, $"{key} must be 0..{MaxTimeoutMs}");
        return (ms, null);
    }

    /// <summary>The error code for a refused precondition phase: a
    /// definite fail and an unobservable unknown are different signals
    /// for the caller, but both are pre-execution (nothing ran), which
    /// is why both codes sit in the journal's pre-execution set.</summary>
    public static string PreconditionCode(VerifyCore.Verdict v) =>
        v == VerifyCore.Verdict.Fail ? "TXN_PRECONDITION_FAILED" : "TXN_PRECONDITION_UNKNOWN";

    /// <summary>The arbitration. The operation's own report is never
    /// the final word when postconditions exist: they re-read the world
    /// after the fact, so they can confirm an operation that errored
    /// mid-way, and they can refuse to confirm one that "succeeded".
    /// Without postconditions, only a clean operation confirms; an
    /// errored one is outcome-unknown, never a silent success.</summary>
    public static (State, string?) Decide(OpOutcome op, bool hasPost,
        VerifyCore.Verdict? postVerdict, bool postThrew)
    {
        if (!hasPost)
            return op == OpOutcome.Succeeded
                ? (State.Confirmed, "operation")
                : (State.OutcomeUnknown, null);
        if (postThrew || postVerdict == null)
            return (State.OutcomeUnknown, null);
        return postVerdict.Value switch
        {
            VerifyCore.Verdict.Pass => (State.Confirmed, "postconditions"),
            VerifyCore.Verdict.Fail => (State.PostconditionFailed, null),
            _ => (State.OutcomeUnknown, null),
        };
    }

    /// <summary>Condense one phase's verify response for the receipt:
    /// verdicts always; the L1 details only when the phase did not
    /// pass or the caller asked for the full receipt (the same staged
    /// disclosure rule as verify itself).</summary>
    public static JsonObject SummarizePhase(JsonObject verifyData, bool full)
    {
        var o = new JsonObject();
        if (verifyData["verdict"] != null) o["verdict"] = verifyData["verdict"]!.DeepClone();
        if (verifyData["checks"] != null) o["checks"] = verifyData["checks"]!.DeepClone();
        if (verifyData["evidenceId"] != null) o["evidenceId"] = verifyData["evidenceId"]!.DeepClone();
        if (verifyData["timedOut"] != null) o["timedOut"] = verifyData["timedOut"]!.DeepClone();
        string verdict = verifyData["verdict"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        if ((full || verdict != "pass") && verifyData["details"] != null)
            o["details"] = verifyData["details"]!.DeepClone();
        return o;
    }

    public static JsonObject BuildReceipt(Parsed p, State state, string? confirmedBy,
        JsonObject? preSummary, JsonObject opSummary, JsonObject? postSummary,
        string? topEvidenceId, long startedSeq)
    {
        var o = new JsonObject
        {
            ["state"] = Name(state),
            ["operationId"] = p.OperationId,
            ["retryAllowed"] = false,
            ["operation"] = opSummary,
            ["startedSeq"] = startedSeq,
            ["note"] = state switch
            {
                State.Confirmed =>
                    "Executed once and confirmed; the journal records it under this operationId. Resending the same operationId is refused (DUPLICATE_OPERATION).",
                State.PostconditionFailed =>
                    "The operation executed once, but the postconditions definitively do not hold; it was NOT retried. Read the details, fix the cause, and use a NEW operationId for another attempt.",
                _ =>
                    "The operation may have taken effect, but the outcome could not be confirmed; it was NOT retried. Do not resend: check the journal and the actual state read-only, then decide.",
            },
        };
        if (confirmedBy != null) o["confirmedBy"] = confirmedBy;
        if (p.TargetRef != null) o["targetRef"] = p.TargetRef;
        if (preSummary != null) o["preconditions"] = preSummary;
        if (postSummary != null) o["postconditions"] = postSummary;
        if (topEvidenceId != null) o["evidenceId"] = topEvidenceId;
        return o;
    }
}
