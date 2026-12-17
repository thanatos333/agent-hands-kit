using DesktopAgent;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;

// Gate 9 regression tests for the review of codex/reflex-fast-path (REVIEW.md high 1-3, mid 12).
internal static class ReviewFixTests
{
    internal static void Run()
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("review fix: " + name);
        }
        static JsonNode J(string s) => JsonNode.Parse(s)!;
        long T(int ms) => Stopwatch.Frequency * ms / 1000;
        int[] xs = [20, 20, 18, 16, 14];

        // A non-shadow follow whose moves land in a counter; the outer gate allows everything.
        (WatchOps.Watch w, Func<int> sent, PlanScheduler s) Follow(string id)
        {
            int n = 0;
            var s = new PlanScheduler(_ => { }, _ => { }, (_, _, _) => { }, (_, _) => Interlocked.Increment(ref n));
            var w = new WatchOps.Watch { Track = new(0), RequireHwnd = 1, Id = id, Input = s, InputBlocked = () => null, ReleaseHeld = false };
            w.ConfigureFollow(J("""{"confirmFrames":2,"maxStepPx":12,"input":{"gain":1,"maxCounts":32}}"""));
            return (w, () => Volatile.Read(ref n), s);
        }
        void Feed(WatchOps.Watch w)
        {
            long now = Stopwatch.GetTimestamp();
            for (int i = 0; i < xs.Length; i++) w.Observe(new(xs[i], 10, 30), now - T(5 * (xs.Length - 1 - i)), 21, 21);
        }
        string? LastBlock(WatchOps.Watch w) => w.Follow!.Snapshot()["input"]!["lastBlock"]?.GetValue<string>();

        // --- high 1a: a watch past its expiry sends no correction even before the tick removes it
        {
            var (w, sent, s) = Follow("expired");
            using (s)
            {
                w.Expires = DateTime.Now.AddMilliseconds(-1);
                Feed(w);
                Check(SpinWait.SpinUntil(() => LastBlock(w) != null, 2000), "expired: corrections reach the gate");
                Thread.Sleep(30);
                Check(sent() == 0 && LastBlock(w) == "WATCH_EXPIRED", $"expired watch sent {sent()} ({LastBlock(w)})");
            }
        }

        // --- high 1b: release-all --clear-watches after a tick copied the list: later corrections are refused
        {
            var (w, sent, s) = Follow("cleared");
            using (s)
            {
                var list = (List<WatchOps.Watch>)typeof(WatchOps).GetField("_watches", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                lock (WatchOps.WatchLock) list.Add(w);
                var copied = new List<WatchOps.Watch>();
                lock (WatchOps.WatchLock) copied.AddRange(list);          // the tick's copy
                var cleared = WatchOps.ReleaseAll(true);
                Check(cleared["watchesCleared"]!.GetValue<int>() >= 1 && w.Removed, "clear marks the watch");
                foreach (var c in copied) if (ReferenceEquals(c, w)) Feed(c); // the tick goes on with its copy
                Check(SpinWait.SpinUntil(() => LastBlock(w) != null, 2000), "cleared: corrections reach the gate");
                Thread.Sleep(30);
                Check(sent() == 0 && LastBlock(w) == "WATCH_REMOVED", $"cleared watch sent {sent()} ({LastBlock(w)})");
            }
        }

        // --- high 1c: an ordinary live watch still sends (the new gate does not block everything)
        {
            var (w, sent, s) = Follow("live");
            using (s)
            {
                w.Expires = DateTime.Now.AddSeconds(30);
                Feed(w);
                Check(SpinWait.SpinUntil(() => sent() >= 1, 2000) && LastBlock(w) == null, $"live watch still sends (sent {sent()}, block {LastBlock(w)})");
            }
        }

        // --- high 2: rights follow a redefinition of the detector (armed -> calibrated, not armed)
        {
            var watch = new WatchOps.Watch { Id = "redefined", Owner = "default", AllowCalibrated = false };
            var armedOld = new WatchOps.Detector { Id = "d", Schema = 2, Fire = true, Armed = true };
            var gate = WatchOps.InputGate(watch, armedOld);
            string? Run() { watch.RequireHwnd = NativeMethods.GetForegroundWindow().ToInt64(); return gate(); }
            var before = Run();
            Check(before != "DETECTOR_NOT_ARMED", "armed detector is not blocked for rights: " + before);
            var calibratedNew = new WatchOps.Detector { Id = "d", Schema = 2, Fire = true, Armed = false };
            armedOld.ReplacedBy = calibratedNew;                          // what `detector add` does now
            Check(Run() == "DETECTOR_NOT_ARMED", "redefined detector's rights apply: " + Run());
            var noRights = new WatchOps.Detector { Id = "d", Schema = 2, Fire = false };
            calibratedNew.ReplacedBy = noRights;
            Check(Run() == "DETECTOR_NO_FIRE_RIGHTS", "chain is followed to the newest definition");
            noRights.Removed = true;
            Check(Run() == "DETECTOR_REMOVED", "removed detector blocks");
            var allowed = new WatchOps.Watch { Id = "allowed", Owner = "default", AllowCalibrated = true };
            var gate2 = WatchOps.InputGate(allowed, new WatchOps.Detector { Schema = 2, Fire = true, Armed = true, ReplacedBy = new() { Schema = 2, Fire = true } });
            allowed.RequireHwnd = NativeMethods.GetForegroundWindow().ToInt64();
            var r2 = gate2();
            Check(r2 != "DETECTOR_NOT_ARMED" && r2 != "DETECTOR_NO_FIRE_RIGHTS", "allowCalibrated still accepts a calibrated redefinition: " + r2);
        }

        // --- high 3: a follow-only fire starts no plan, so a pending key plan is not superseded
        {
            var followOnly = new WatchOps.Watch { Track = new(0), RequireHwnd = 1, ReleaseHeld = false };
            followOnly.ConfigureFollow(J("""{"input":{"gain":1}}"""));
            Check(followOnly.Acts && !followOnly.StartsPlan, "follow-only acts without a plan");
            Check(new WatchOps.Watch { ReleaseHeld = true }.StartsPlan, "releaseHeld still starts its (release) plan");
            Check(new WatchOps.Watch { ReleaseHeld = false, Then = [new("a", 5, 0)] }.StartsPlan, "then still starts a plan");
            var trace = new ConcurrentQueue<string>();
            using var plans = new PlanScheduler(k => trace.Enqueue("+" + k), k => trace.Enqueue("-" + k),
                (_, origin, reason) => trace.Enqueue(origin + "/" + (reason ?? "superseded")), (_, _) => trace.Enqueue("move"));
            plans.Start([new("a", 20, 80)], 0, false, "keys", () => null);
            // the fire path as the watcher runs it
            if (followOnly.StartsPlan) plans.Start(followOnly.Then, followOnly.SettleMs, followOnly.ReleaseHeld, "watch:f", () => null);
            plans.Move(3, 0, () => null, _ => { });
            Check(SpinWait.SpinUntil(() => trace.Contains("-a"), 2000), "pending key plan still runs: " + string.Join(",", trace));
            Check(!trace.Contains("keys/superseded") && trace.Contains("+a") && trace.Contains("move"),
                "key plan not superseded, mouse moved: " + string.Join(",", trace));
        }

        // --- mid 12: program validation accepts the key tokens hold accepts (vk:, scan:), rejects bad ones as BAD_ARGUMENT
        {
            JsonObject Hold(string k) => new() { ["do"] = "hold", ["key"] = k, ["ms"] = 50 };
            bool Accepts(params JsonObject[] steps)
            {
                try { Server.CheckProgramKeys(steps); return true; }
                catch (AgentError e) when (e.Code == "BAD_ARGUMENT") { return false; }
            }
            Check(Accepts(Hold("vk:65")), "program hold vk:65");
            Check(Accepts(Hold("scan:0x1E")), "program hold scan:0x1E");
            Check(Accepts(Hold("a")), "program hold name");
            Check(!Accepts(Hold("vk:zz")) && !Accepts(Hold("vk:70000")) && !Accepts(Hold("nosuchkey")), "bad hold key is BAD_ARGUMENT");
            Check(Accepts(new JsonObject { ["do"] = "key", ["chord"] = "ctrl+a" }) &&
                !Accepts(new JsonObject { ["do"] = "key", ["chord"] = "nosuchkey" }), "key chord: names only, as before");
        }

        // --- mid 10: the CLI does not report a delta request answered by a plain snapshot as success
        {
            JsonObject Req(string extra) => (JsonObject)J("{\"action\":\"snapshot\"" + extra + "}");
            JsonNode Plain = J("{\"ok\":true,\"data\":{\"window\":{\"hwnd\":1},\"elements\":[]}}");
            JsonNode Delta = J("{\"ok\":true,\"data\":{\"v\":1,\"mode\":\"delta\",\"revision\":5,\"timedOut\":true}}");
            foreach (var extra in new[] { ",\"deltaSession\":\"j\"", ",\"deltaSession\":\"j\",\"since\":7,\"waitChangeMs\":3000", ",\"since\":7", ",\"waitChangeMs\":10" })
            {
                Check(DesktopAgent.Program.DeltaUnsupported(Req(extra), Plain) != null, "ignored delta options are an error: " + extra);
                Check(DesktopAgent.Program.DeltaUnsupported(Req(extra), Delta) == null, "real delta reply passes: " + extra);
            }
            Check(DesktopAgent.Program.DeltaUnsupported(Req(""), Plain) == null, "plain snapshot unaffected");
        }

        // --- low 14: a false Acquire is counted under its real cause, not always as a timeout
        {
            int to = 0, po = 0, pr = 0;
            FrameProbe.Tally(DxgiCapture.AcquireKind.Timeout, ref to, ref po, ref pr);
            FrameProbe.Tally(DxgiCapture.AcquireKind.PointerOnly, ref to, ref po, ref pr);
            FrameProbe.Tally(DxgiCapture.AcquireKind.PointerOnly, ref to, ref po, ref pr);
            FrameProbe.Tally(DxgiCapture.AcquireKind.Protected, ref to, ref po, ref pr);
            Check(to == 1 && po == 2 && pr == 1, $"tally timeouts={to} pointerOnly={po} protected={pr}");
            bool threw = false;
            try { FrameProbe.Tally(DxgiCapture.AcquireKind.Frame, ref to, ref po, ref pr); } catch (InvalidOperationException) { threw = true; }
            Check(threw, "a false Acquire with kind Frame is an error");
            // the native layer: true <=> Frame, false => Timeout/PointerOnly/Protected (live desktop, 300 ms).
            // ahk_dxgi.dll is built locally (dxgi\build.cmd), not by CI: without it only the tally is checked.
            if (!System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "ahk_dxgi.dll")))
                Console.WriteLine("REVIEW_FIX_ACQUIRE_KINDS skipped (no ahk_dxgi.dll)");
            else
            {
                using var dx = new DxgiCapture();
                var seen = new HashSet<DxgiCapture.AcquireKind>();
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 300)
                {
                    try
                    {
                        bool got = dx.Acquire(5);
                        var kind = dx.LastAcquire();
                        seen.Add(kind);
                        Check(got == (kind == DxgiCapture.AcquireKind.Frame), $"Acquire {got} with kind {kind}");
                        Check(kind is >= DxgiCapture.AcquireKind.Frame and <= DxgiCapture.AcquireKind.Protected, "kind range " + kind);
                    }
                    finally { dx.Release(); }
                }
                Console.WriteLine("REVIEW_FIX_ACQUIRE_KINDS " + string.Join(",", seen));
            }
        }

        Console.WriteLine("REVIEW_FIX_WATCH_OK");
    }
}
