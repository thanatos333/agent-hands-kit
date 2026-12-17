using DesktopAgent;
using System.Text.Json.Nodes;

internal static class LocalProgramTests
{
    internal static void Run(Action<string,bool> check)
    {
        const string graph = """
        {"start":"scan","intervalMs":4,"maxInputs":2,"maxMs":100,"states":{
         "scan":{"timeoutMs":8,"onTimeout":"retry","cases":[{"when":{"process":"ready"},"step":{"do":"key","chord":"a"},"next":"scan"}]},
         "retry":{"cases":[{"when":{"process":"fallback"},"step":{"do":"noop"},"next":"done"}]}}}
        """;
        JsonObject Spec() => JsonNode.Parse(graph)!.AsObject();
        int sent = 0;
        long time = 0;
        JsonObject Run(JsonObject spec, Func<JsonObject,bool> match, bool dry = false)
        {
            sent = 0;
            time = 0;
            return new LocalProgram(spec).Run(() => time, ms => time += ms, a => a(), match, _ => sent++, dry);
        }
        bool Reason(JsonObject result, string reason) => (string?)result["reason"] == reason;
        var r = Run(Spec(), c => (string?)c["process"] == "fallback");
        check("program timeout recovery must match again", Reason(r, "done") && sent == 0 && time == 12 && (int?)r["recoveries"] == 1);
        check("program no blind recovery", Reason(Run(Spec(), _ => false), "timeout") && sent == 0);
        check("program action budget", Reason(Run(Spec(), _ => true), "maxInputs") && sent == 2);
        check("program dry-run never sends", Reason(Run(Spec(), _ => true, true), "maxInputs") && sent == 0);
        var s = Spec();
        s["states"]!["scan"]!["maxVisits"] = 1;
        check("program stuck state", Reason(Run(s, _ => true), "maxVisits") && sent == 1);
        s = Spec();
        s["maxSteps"] = 1;
        check("program step limit", Reason(Run(s, _ => true), "maxSteps") && sent == 1);
        s = Spec();
        s["interrupt"] = new JsonObject { ["process"] = "halt" };
        check("program interrupt takes precedence", Reason(Run(s, _ => true), "interrupt") && sent == 0);
        s = Spec();
        s["maxMs"] = 6;
        check("program global deadline", Reason(Run(s, _ => false), "deadline") && time == 6);
        s = Spec();
        s["pauseWhile"] = new JsonObject { ["process"] = "paused" };
        r = Run(s, c => (string?)c["process"] == "paused" ? time < 12 : (string?)c["process"] == "fallback");
        check("program resumes with fresh observation", Reason(r, "done") && (int?)r["pauses"] == 3 && sent == 0);
        check("program pause respects deadline", Reason(Run(s, _ => true), "deadline") && sent == 0);
        int calls = 0;
        check("program rechecks before dispatch", Reason(Run(Spec(), _ => ++calls == 1), "changed") && sent == 0);
        foreach (string invalid in new[] { graph.Replace("done", "missing"), graph.Replace("noop", "raw"),
            graph.Replace("ready", ""), graph.Replace("maxInputs", "typo"), graph.Replace("onTimeout","then"),
            graph.Replace("\"onTimeout\":\"retry\"", "\"onTimeout\":\"done\"") })
        {
            bool refused = false;
            try { _ = new LocalProgram(JsonNode.Parse(invalid)!.AsObject()); }
            catch (ArgumentException) { refused = true; }
            check("program rejects malformed graph", refused);
        }
    }
}
