using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Sequence outcome tests: a failed sequence report must read as a
/// failure (the PRACTICAL trial, 2026-12-19, found a timed-out expect coming
/// back under a top-level ok), and a condition wait that timed out must leave
/// a structured trace naming the condition. No desktop.</summary>
internal static class SequenceOutcomeTests
{
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    internal static void Run(Action<string, bool> check)
    {
        // --- FailureOf: success reports carry no failure
        check("failureof success report is null",
            SequenceOutcome.FailureOf(J("{\"executed\":3,\"totalMs\":120.5}")) == null);
        check("failureof empty error is null",
            SequenceOutcome.FailureOf(J("{\"executed\":0,\"error\":\"\"}")) == null);
        check("failureof non-string error is null",
            SequenceOutcome.FailureOf(J("{\"executed\":0,\"error\":42}")) == null);

        // --- FailureOf: the code and message come from the report
        var f = SequenceOutcome.FailureOf(J("{\"executed\":1,\"failedAt\":1,\"code\":\"EXPECT_FAILED\",\"error\":\"expectation not met within 3000ms\"}"));
        check("failureof expect failure reads code and message",
            f is { Code: "EXPECT_FAILED", Message: "expectation not met within 3000ms" });
        f = SequenceOutcome.FailureOf(J("{\"executed\":0,\"code\":\"PRECOND_FAILED\",\"error\":\"precondition not met within 3000ms\"}"));
        check("failureof precond failure reads code", f is { Code: "PRECOND_FAILED" });
        f = SequenceOutcome.FailureOf(J("{\"executed\":2,\"error\":\"boom\"}"));
        check("failureof missing code falls back to STEP_FAILED", f is { Code: "STEP_FAILED", Message: "boom" });
        f = SequenceOutcome.FailureOf(J("{\"executed\":2,\"code\":\"\",\"error\":\"boom\"}"));
        check("failureof empty code falls back to STEP_FAILED", f is { Code: "STEP_FAILED" });

        // --- ConditionTrace: shape
        var cond = J("{\"uiaText\":\"Saved\"}");
        var trace = SequenceOutcome.ConditionTrace("expect", 3000, cond, "uiaText: 'Draft'");
        check("trace kind and timeout",
            trace["kind"]!.GetValue<string>() == "expect" && trace["timeoutMs"]!.GetValue<int>() == 3000);
        check("trace observed kept", trace["observed"]!.GetValue<string>() == "uiaText: 'Draft'");
        check("trace condition kept",
            (trace["condition"] as JsonObject)?["uiaText"]?.GetValue<string>() == "Saved");

        // --- ConditionTrace: the condition is a copy, not the live object
        cond["uiaText"] = "Changed";
        check("trace condition is deep-cloned",
            (trace["condition"] as JsonObject)?["uiaText"]?.GetValue<string>() == "Saved");

        // --- the two kinds the server produces
        check("trace precond kind",
            SequenceOutcome.ConditionTrace("precond", 5000, J("{\"windowExists\":\"x\"}"), "none")["kind"]!.GetValue<string>() == "precond");
    }
}
