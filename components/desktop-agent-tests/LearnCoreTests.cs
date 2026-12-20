using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Learning-and-adjustment v1 tests: re-observation strategy
/// parsing and interval picking (ReobsCore), the journal's learning
/// context (ctx extraction, reason derivation, phase, JSON round-trip
/// of the new fields and of legacy lines), and recovery-factor
/// classification (RecoveryCore). All offline: entries are hand-built
/// records, requests are parsed JSON.</summary>
internal static class LearnCoreTests
{
    private static JsonObject Req(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JournalCore.Entry E(long seq, string action, string result,
        bool executed = true, string? code = null, string target = "",
        string? trial = null, string? step = null, string? env = null, bool terminal = false,
        string ts = "2026-12-20T10:00:00.000+09:00") =>
        new(seq, ts, action, null, target, result, code, executed, null, null, null,
            Proc: "proc/1", Step: step, Trial: trial, Env: env, Terminal: terminal);

    internal static void Run(Action<string, bool> check)
    {
        // ------------------------------------------------ ReobsCore.Parse
        var absent = ReobsCore.Parse(Req("{}"));
        check("reobs absent is current/250/not-present",
            absent == ("current", 250, false, null));
        var cur = ReobsCore.Parse(Req("""{"reobs":{"strategy":"current"}}"""));
        check("reobs current explicit", cur.Strategy == "current" && cur.Present && cur.Error == null);
        check("reobs current with 150 refused",
            ReobsCore.Parse(Req("""{"reobs":{"strategy":"current","intervalMs":150}}""")).Error != null);
        var fx = ReobsCore.Parse(Req("""{"reobs":{"strategy":"fixed","intervalMs":80}}"""));
        check("reobs fixed 80", fx == ("fixed", 80, true, null));
        check("reobs fixed without interval refused",
            ReobsCore.Parse(Req("""{"reobs":{"strategy":"fixed"}}""")).Error != null);
        check("reobs interval outside candidates refused",
            ReobsCore.Parse(Req("""{"reobs":{"strategy":"fixed","intervalMs":100}}""")).Error != null);
        var sig = ReobsCore.Parse(Req("""{"reobs":{"strategy":"signal"}}"""));
        check("reobs signal defaults to 150 fallback", sig == ("signal", 150, true, null));
        var sig2 = ReobsCore.Parse(Req("""{"reobs":{"strategy":"signal","intervalMs":250}}"""));
        check("reobs signal with 250 fallback", sig2 == ("signal", 250, true, null));
        var his = ReobsCore.Parse(Req("""{"reobs":{"strategy":"history"}}"""));
        check("reobs history defaults to 150 fallback", his == ("history", 150, true, null));
        check("reobs unknown strategy refused",
            ReobsCore.Parse(Req("""{"reobs":{"strategy":"psychic"}}""")).Error != null);
        check("reobs unknown key refused",
            ReobsCore.Parse(Req("""{"reobs":{"strategy":"fixed","intervalMs":80,"x":1}}""")).Error != null);
        check("reobs non-object refused",
            ReobsCore.Parse(Req("""{"reobs":"fixed"}""")).Error != null);

        // ------------------------------------------------ ReobsCore.PickInterval
        check("pick interval: no samples -> 150", ReobsCore.PickInterval(new List<long>()) == 150);
        check("pick interval: fast median -> 80",
            ReobsCore.PickInterval(new List<long> { 260, 300, 340 }) == 80);
        check("pick interval: mid median -> 150",
            ReobsCore.PickInterval(new List<long> { 500, 600, 700 }) == 150);
        check("pick interval: slow median -> 250",
            ReobsCore.PickInterval(new List<long> { 900, 1200, 2000 }) == 250);
        check("pick interval: boundary 350 -> 80, 351 -> 150",
            ReobsCore.PickInterval(new List<long> { 350 }) == 80 &&
            ReobsCore.PickInterval(new List<long> { 351 }) == 150);
        check("pick interval: boundary 800 -> 150, 801 -> 250",
            ReobsCore.PickInterval(new List<long> { 800 }) == 150 &&
            ReobsCore.PickInterval(new List<long> { 801 }) == 250);

        // ------------------------------------------------ JournalCore.CtxOf
        var ctx = JournalCore.CtxOf(Req("""{"ctx":{"proc":"p/1","step":"s1","trial":"t1","env":"mock/steady","applied":"x=1","terminal":true}}"""));
        check("ctx full parse", ctx == new JournalCore.Ctx("p/1", "s1", "t1", "mock/steady", "x=1", true));
        var noctx = JournalCore.CtxOf(Req("{}"));
        check("ctx absent is all-null", noctx == new JournalCore.Ctx(null, null, null, null, null, false));
        var badctx = JournalCore.CtxOf(Req("""{"ctx":"nope"}"""));
        check("ctx malformed is ignored, not an error", badctx == new JournalCore.Ctx(null, null, null, null, null, false));
        var partctx = JournalCore.CtxOf(Req("""{"ctx":{"step":42,"trial":"t9"}}"""));
        check("ctx non-string members ignored", partctx.Trial == "t9" && partctx.Step == null);

        // ------------------------------------------------ phase derivation
        check("phase pre when not executed", E(1, "click", "error", executed: false).Phase == "pre");
        check("phase maybe-sent when executed+unknown", E(1, "click", "unknown").Phase == "maybe-sent");
        check("phase confirmed when executed+ok", E(1, "click", "ok").Phase == "confirmed");
        check("phase confirmed when executed+fail (a definite no)", E(1, "verify", "fail").Phase == "confirmed");

        // ------------------------------------------------ DeriveReason
        var vdet = Req("""{"verdict":"fail","details":{"a":{"verdict":"pass","reason":"fine"},"b":{"verdict":"fail","reason":"element not found (complete scan)"}}}""");
        check("reason: first non-pass check reason",
            JournalCore.DeriveReason("verify", vdet) == "element not found (complete scan)");
        check("reason: L0 pass without details",
            JournalCore.DeriveReason("verify", Req("""{"verdict":"pass"}""")) == "all checks passed");
        check("reason: transaction state",
            JournalCore.DeriveReason("transaction", Req("""{"state":"outcome-unknown"}""")) == "outcome-unknown");
        check("reason: other actions have none",
            JournalCore.DeriveReason("click", Req("""{"verdict":"pass"}""")) == null);

        // ------------------------------------------------ entry JSON round-trip
        var full = new JournalCore.Entry(7, "2026-12-20T10:00:00.000+09:00", "verify", "op1",
            "win:M checks:2", "pass", null, true, "v3", null, null,
            "proc/1", "step-a", "trial-9", "mock/reobs", "reobs:signal/150 scans:3", 812, "all checks passed", true);
        var rt = JournalCore.FromJson(JournalCore.ToJson(full));
        check("entry round-trip keeps learning fields", rt == full);
        var legacy = JournalCore.FromJson(Req("""{"seq":3,"ts":"2026-12-20T09:00:00.000+09:00","action":"click","result":"ok","executed":true,"target":"el:e1"}"""));
        check("legacy line reads back with null context",
            legacy != null && legacy.Proc == null && legacy.ElapsedMs == null && !legacy.Terminal && legacy.Phase == "confirmed");

        // ------------------------------------------------ RecoveryCore
        // time-only: fail, retry, pass; nothing between.
        var eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "T1", step: "open", target: "win:M checks:1"),
            E(2, "verify", "pass", trial: "T1", step: "open", target: "win:M checks:1"),
        });
        check("recovery time-only", eps.Count == 1 && eps[0].Factor == "time-only" && eps[0].FailCount == 1 && eps[0].Closed);

        // research-same-target: a snapshot intervenes, same target.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "T2", step: "open", target: "win:M checks:1"),
            E(2, "snapshot", "ok", trial: "T2", step: "look"),
            E(3, "verify", "pass", trial: "T2", step: "open", target: "win:M checks:1"),
        });
        check("recovery research-same-target", eps.Count == 1 && eps[0].Factor == "research-same-target");

        // research onto a DIFFERENT target: not attributable.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "T3", step: "open", target: "win:M checks:1"),
            E(2, "links", "ok", trial: "T3", step: "look"),
            E(3, "verify", "pass", trial: "T3", step: "open", target: "win:OTHER checks:1"),
        });
        check("recovery research different target is unclassified", eps.Count == 1 && eps[0].Factor == "unclassified");

        // env-change: the success ran under another environment class.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "T4", step: "open", env: "app/cold"),
            E(2, "verify", "pass", trial: "T4", step: "open", env: "app/warm"),
        });
        check("recovery env-change", eps.Count == 1 && eps[0].Factor == "env-change");

        // overlapping interventions: unclassified.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "T5", step: "open", env: "a", target: "win:M checks:1"),
            E(2, "snapshot", "ok", trial: "T5", step: "look", env: "a"),
            E(3, "verify", "pass", trial: "T5", step: "open", env: "b", target: "win:M checks:1"),
        });
        check("recovery overlapping interventions unclassified", eps.Count == 1 && eps[0].Factor == "unclassified");

        // unresolved, trial still open vs closed by a terminal entry.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "T6", step: "open"),
        });
        check("recovery unresolved open", eps.Count == 1 && eps[0].Factor == "unresolved" && !eps[0].Closed);
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "T7", step: "open"),
            E(2, "snapshot", "ok", trial: "T7", step: "end", terminal: true),
        });
        check("recovery unresolved closed by terminal", eps.Count == 1 && eps[0].Factor == "unresolved" && eps[0].Closed);

        // regression (live-trial finding): an observation recorded under
        // the SAME step is an intervention, not the closing success.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "R1", step: "s1", target: "win:M checks:1"),
            E(2, "snapshot", "ok", trial: "R1", step: "s1"),
            E(3, "verify", "pass", trial: "R1", step: "s1", target: "win:M checks:1"),
        });
        check("recovery same-step snapshot is research, not the success",
            eps.Count == 1 && eps[0].Factor == "research-same-target");
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "R2", step: "s1", target: "win:M checks:1"),
            E(2, "snapshot", "ok", trial: "R2", step: "s1"),
            E(3, "launch", "unknown", trial: "R2", step: "s1"),
            E(4, "verify", "pass", trial: "R2", step: "s1", target: "win:M checks:1"),
        });
        check("recovery same-step snapshot+launch is unclassified",
            eps.Count == 1 && eps[0].Factor == "unclassified");
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "R3", step: "s1", target: "win:M checks:1"),
            E(2, "windows", "ok", trial: "R3", step: "s1"),
            E(3, "verify", "pass", trial: "R3", step: "s1", target: "win:M checks:1"),
        });
        check("recovery other-action ok does not close the episode",
            eps.Count == 1 && eps[0].Factor == "time-only" && eps[0].SuccessSeq == 3);

        // a pre-execution refusal opens nothing.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "error", executed: false, code: "BAD_ARGUMENT", trial: "T8", step: "open"),
            E(2, "verify", "pass", trial: "T8", step: "open"),
        });
        check("recovery pre-execution refusal opens no episode", eps.Count == 0);

        // a transaction marker is not an attempt; its terminal entry is.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "transaction", "unknown", code: "TXN_STARTED", trial: "T9", step: "send"),
            E(2, "transaction", "ok", trial: "T9", step: "send"),
        });
        check("recovery txn marker opens no episode", eps.Count == 0);

        // repeated failures fold into one episode with a count.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "T10", step: "open"),
            E(2, "verify", "unknown", trial: "T10", step: "open"),
            E(3, "verify", "pass", trial: "T10", step: "open"),
        });
        check("recovery repeated failures fold, unknown counts as an attempt",
            eps.Count == 1 && eps[0].FailCount == 2 && eps[0].Factor == "time-only");

        // two separate episodes for the same step.
        eps = RecoveryCore.Classify(new List<JournalCore.Entry>
        {
            E(1, "verify", "fail", trial: "T11", step: "open"),
            E(2, "verify", "pass", trial: "T11", step: "open"),
            E(3, "verify", "fail", trial: "T11", step: "open"),
            E(4, "verify", "pass", trial: "T11", step: "open"),
        });
        check("recovery two episodes for one step", eps.Count == 2);

        // contextless failures are counted, never classified.
        var sum = RecoveryCore.Summarize(new List<JournalCore.Entry>
        {
            E(1, "click", "unknown"),
            E(2, "verify", "fail", trial: "T12", step: "open"),
            E(3, "verify", "pass", trial: "T12", step: "open"),
        });
        check("recovery summarize counts contextless failures",
            sum["contextlessFailures"]!.GetValue<int>() == 1 && sum["episodeCount"]!.GetValue<int>() == 1 &&
            ((JsonObject)sum["counts"]!)["time-only"]!.GetValue<int>() == 1);
    }
}
