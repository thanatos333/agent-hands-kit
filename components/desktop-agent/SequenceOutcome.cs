using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Pure decisions about a finished sequence report: whether it
/// failed, and the structured trace of a condition wait that timed out.
/// Extracted from Server.cs so the offline unit tests can cover them; the
/// server supplies the report, this file reads it. (The same pure-core split
/// as WaitCore / GoalCore.)</summary>
internal static class SequenceOutcome
{
    /// <summary>The failure a sequence report carries, or null when the
    /// sequence ran to completion. The code falls back to STEP_FAILED when
    /// the report names none, so the caller always has a stable code to
    /// surface.</summary>
    internal static (string Code, string Message)? FailureOf(JsonObject seqResult)
    {
        if (seqResult["error"] is not JsonValue ev || !ev.TryGetValue<string>(out var message) || message.Length == 0)
            return null;
        string code = seqResult["code"] is JsonValue cv && cv.TryGetValue<string>(out var c) && c.Length > 0
            ? c : "STEP_FAILED";
        return (code, message);
    }

    /// <summary>The trace of one condition wait that timed out: which wait it
    /// was ("precond" or "expect"), the timeout it waited out, the condition
    /// itself (deep-cloned, so later mutation of the step object cannot
    /// rewrite the record), and the last observed state. RunSequence attaches
    /// it to the result as "failedCondition", so the timed-out condition is
    /// readable from the result without parsing the error message.</summary>
    internal static JsonObject ConditionTrace(string kind, int timeoutMs, JsonObject condition, string observed) =>
        new()
        {
            ["kind"] = kind,
            ["timeoutMs"] = timeoutMs,
            ["condition"] = condition.DeepClone(),
            ["observed"] = observed,
        };
}
