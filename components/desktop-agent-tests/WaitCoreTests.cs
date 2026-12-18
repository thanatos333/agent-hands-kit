using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>SPEC-3 offline tests: waitPolicy parsing (strict keys, ranges),
/// condition-source classification, and the WaitContext planner on a virtual
/// clock — signal before/after subscription, total notification loss, signal
/// bursts, true→false→true stability resets, not-conditions, deadline ties,
/// stale generations and the 4-wait subscription cap. No desktop.</summary>
internal static class WaitCoreTests
{
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;
    private static (WaitPolicy? p, string? e) Parse(string? json, int timeout = 5000)
        => WaitCore.ParsePolicy(json == null ? null : JsonNode.Parse(json), timeout);

    internal static void Run(Action<string, bool> check)
    {
        // --- policy parsing
        check("policy absent keeps legacy poll", Parse(null).p == null && Parse(null).e == null);
        check("policy signal defaults stableMs 0", Parse("{\"mode\":\"signal\"}").p is { StableMs: 0 });
        check("policy stableMs kept", Parse("{\"mode\":\"signal\",\"stableMs\":40}").p is { StableMs: 40 });
        check("policy unknown key rejected", Parse("{\"mode\":\"signal\",\"speed\":1}").e?.Contains("unknown key") == true);
        check("policy missing mode rejected", Parse("{\"stableMs\":10}").e?.Contains("mode") == true);
        check("policy mode poll rejected", Parse("{\"mode\":\"poll\"}").e?.Contains("signal") == true);
        check("policy non-object rejected", Parse("\"signal\"").e != null);
        check("policy stableMs negative rejected", Parse("{\"mode\":\"signal\",\"stableMs\":-1}").e != null);
        check("policy stableMs 5001 rejected", Parse("{\"mode\":\"signal\",\"stableMs\":5001}").e != null);
        check("policy stableMs non-integer rejected", Parse("{\"mode\":\"signal\",\"stableMs\":1.5}").e != null);
        check("policy stableMs over timeout rejected", Parse("{\"mode\":\"signal\",\"stableMs\":600}", 500).e?.Contains("exceeds") == true);
        check("policy stableMs at timeout ok", Parse("{\"mode\":\"signal\",\"stableMs\":500}", 500).p != null);
        check("timeout explicit below 100 rejected", WaitCore.ValidateTimeout(JsonValue.Create(50), "timeoutMs") != null);
        check("timeout explicit 60001 rejected", WaitCore.ValidateTimeout(JsonValue.Create(60001), "timeoutMs") != null);
        check("timeout explicit string rejected", WaitCore.ValidateTimeout(JsonValue.Create("5000"), "timeoutMs") != null);
        check("timeout explicit in range ok", WaitCore.ValidateTimeout(JsonValue.Create(2000), "timeoutMs") == null);
        check("timeout absent ok", WaitCore.ValidateTimeout(null, "timeoutMs") == null);

        // --- source classification
        check("classify windowExists = window", WaitCore.Classify(J("{\"windowExists\":\"x\"}")) == WaitSource.Window);
        check("classify window+process = window", WaitCore.Classify(J("{\"window\":\"x\",\"process\":\"p\"}")) == WaitSource.Window);
        check("classify uiaText = uia", WaitCore.Classify(J("{\"uiaText\":\"x\"}")) == WaitSource.Uia);
        check("classify window+uia = mixed", WaitCore.Classify(J("{\"windowExists\":\"x\",\"uiaText\":\"y\"}")) == (WaitSource.Window | WaitSource.Uia));
        check("classify pixel = poll", WaitCore.Classify(J("{\"pixel\":[1,2,\"#000000\"]}")) == WaitSource.Poll);
        check("classify not(uiaText) = uia", WaitCore.Classify(J("{\"not\":{\"uiaText\":\"x\"}}")) == WaitSource.Uia);
        check("classify not(windowGone)+text = window", WaitCore.Classify(J("{\"not\":{\"windowGone\":\"x\"},\"text\":\"y\"}")) == WaitSource.Window);
        check("source names", WaitCore.SourceName(WaitSource.Window) == "window" && WaitCore.SourceName(WaitSource.Uia) == "uia"
            && WaitCore.SourceName(WaitSource.Window | WaitSource.Uia) == "mixed" && WaitCore.SourceName(WaitSource.Poll) == "poll");

        // --- planner: immediate signal wake, fallback schedule
        {
            var c = new WaitContext(1000, 2000, 0);
            check("initial wake is periodic 150", c.NextWakeMs(1000) == 1150);
            check("initial false check not met", !c.RecordCheck(1000, false, false) && c.Checks == 1 && c.FallbackChecks == 0);
            c.OnSignal(c.Generation);
            check("signal wakes now", c.NextWakeMs(1010) == 1010 && c.Signals == 1);
            check("signal check met at once (stable 0)", c.RecordCheck(1012, true, false));
            check("stats shape", c.Stats("window")["checks"]!.GetValue<int>() == 2 && c.Stats("window")["signals"]!.GetValue<int>() == 1);
        }
        // --- total notification loss: periodic check still detects
        {
            var c = new WaitContext(0, 2000, 0);
            c.RecordCheck(0, false, false);
            check("no signal: wake stays periodic", c.NextWakeMs(10) == 150);
            check("fallback check detects", c.RecordCheck(150, true, true) && c.FallbackChecks == 1 && c.Signals == 0);
        }
        // --- burst coalescing: signal checks at most every 5 ms, periodic not postponed
        {
            var c = new WaitContext(0, 5000, 0);
            c.RecordCheck(0, false, false);
            c.OnSignal(c.Generation); c.RecordCheck(10, false, false); // signal check at 10
            for (int i = 0; i < 50; i++) c.OnSignal(c.Generation);
            check("burst counted, wake throttled to +5ms", c.Signals == 51 && c.NextWakeMs(11) == 15);
            var c2 = new WaitContext(0, 5000, 0);
            c2.RecordCheck(0, false, false);
            for (int i = 0; i < 100; i++) c2.OnSignal(c2.Generation);
            check("burst does not postpone periodic beyond its slot", c2.NextWakeMs(140) <= 150);
        }
        // --- stability: true→false→true resets, no early success
        {
            var c = new WaitContext(0, 5000, 100);
            check("stable: first true not yet met", !c.RecordCheck(0, true, false));
            check("stable: wake at stability deadline", c.NextWakeMs(10) == 100);
            check("stable: false resets", !c.RecordCheck(50, false, false) && c.FirstTrueMs == null);
            check("stable: true again restarts", !c.RecordCheck(60, true, false));
            check("stable: 99ms not enough", !c.RecordCheck(159, true, false));
            check("stable: exactly 100ms met", c.RecordCheck(160, true, false));
        }
        // --- deadline: a true after the deadline is never adopted
        {
            var c = new WaitContext(0, 1000, 0);
            c.RecordCheck(0, false, false);
            check("post-deadline true rejected", !c.RecordCheck(1001, true, true));
            var c2 = new WaitContext(0, 1000, 40);
            c2.RecordCheck(980, true, false);
            check("stability completing after deadline rejected", !c2.RecordCheck(1020, true, false));
        }
        // --- stale generation / disposed callbacks ignored
        {
            var c = new WaitContext(0, 1000, 0);
            c.OnSignal(c.Generation + 999);
            check("stale generation ignored", c.Signals == 0 && !c.SignalPending);
            c.MarkDisposed(); c.OnSignal(c.Generation);
            check("disposed context ignores signals", c.Signals == 0);
        }
        // --- subscription cap: 4 concurrent, 5th refused, release frees, 10k cycles leave 0
        {
            var leases = new List<IDisposable>();
            for (int i = 0; i < WaitCore.MaxConcurrentWaits; i++) leases.Add(WaitSlots.TryAcquire()!);
            check("cap: 5th acquire refused", WaitSlots.TryAcquire() == null && WaitSlots.Active == 4);
            leases[0].Dispose(); leases[0].Dispose();
            check("cap: double dispose releases once", WaitSlots.Active == 3);
            var extra = WaitSlots.TryAcquire();
            check("cap: acquire after release ok", extra != null);
            if (extra != null) leases.Add(extra);
            foreach (var l in leases) l.Dispose();
            bool ok = WaitSlots.Active == 0;
            for (int i = 0; i < 10000 && ok; i++) { using var one = WaitSlots.TryAcquire(); if (one == null) ok = false; }
            check("cap: 10000 acquire/release cycles leave 0", ok && WaitSlots.Active == 0);
        }
    }
}
