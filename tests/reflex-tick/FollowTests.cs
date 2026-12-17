using DesktopAgent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json.Nodes;

internal static class FollowTests
{
    internal static void Run()
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
        }
        static void Reject(Action action)
        {
            try { action(); }
            catch (AgentError ex) when (ex.Code == "BAD_ARGUMENT") { return; }
            throw new Exception("invalid program accepted");
        }
        Reject(() => new WatchOps.Watch { Track = new(10) }.ConfigureFollow(new JsonObject()));
        Reject(() => new WatchOps.Watch { Shadow = true }.ConfigureFollow(new JsonObject()));
        foreach (var bad in new[] { """{"confirmFrames":1}""", """{"maxStepPx":0}""",
            """{"deadbandPx":-1}""", """{"confirmFrames":2.5}""", """{"then":[]}""", "true" })
            Reject(() => FollowProgram.Parse(JsonNode.Parse(bad)!));

        var state = new List<string>();
        var program = FollowProgram.Parse(new JsonObject { ["maxStepPx"] = 5 });
        program.Changed = state.Add;
        long T(int ms) => Stopwatch.Frequency * ms / 1000;
        FollowProgram.Output Step(int ms, int samples, int x = 6, int y = 8) =>
            program.Update(new(x, y, x, y, samples), T(ms), T(ms), 0, 0);
        var lost = new FollowProgram.Output("lost");
        var pending = new FollowProgram.Output("confirming");
        Check(program.Update(null, 0, 0, 0, 0).State == "waiting", "initial wait");
        Check(Step(0, 1) == pending && Step(5, 2) == pending, "no unconfirmed movement");
        Check(Step(10, 3) == new FollowProgram.Output("following", 3, 4), "vector limit");
        Check(Step(15, 4, 0, 1) == new FollowProgram.Output("following"), "deadband");
        Check(program.Update(null, 0, 0, 0, 0) == lost, "loss stops motion");
        Check(program.Update(null, 0, 0, 0, 0) == lost, "repeated loss");
        Check(Step(30, 1) == pending && Step(35, 2) == pending && Step(40, 3).Dx == 3, "recovery");
        Check(program.Snapshot()["recoveries"]!.GetValue<int>() == 1, "recovery count");
        Check(string.Join(",", state) == "confirming,following,lost,confirming,following", "transitions only");
        Check(Step(45, 1) == pending, "jump resets");
        Check(Step(45, 2) == lost, "duplicate timestamp");
        Check(program.Update(new(6, 8, 6, 8, 3), T(50), T(150), 0, 0) == lost, "reject stale");
        Step(200, 1); Step(205, 2); Step(210, 3);
        program.Expire(T(310));
        Check(state[^1] == "lost" && Step(315, 4) == pending, "timeout without samples");

        var watch = new WatchOps.Watch { Shadow = true, Track = new(0), Id = "probe" };
        watch.ConfigureFollow(new JsonObject { ["confirmFrames"] = 2 });
        long now = Stopwatch.GetTimestamp();
        watch.Observe(new(20, 10, 30), now - T(5), 21, 21);
        watch.Observe(new(20, 10, 30), now, 21, 21);
        Check(!watch.Acts && watch.Follow!.Snapshot()["dx"]!.GetValue<double>() == 10, "crop center correction");
        watch.Observe(null);
        Check(watch.Follow!.Snapshot()["dx"]!.GetValue<double>() == 0, "missing observation");
        var group = new MultiTrack(2, 0);
        var selector = new WatchOps.Watch { Shadow = true, Track = new(0), Multi = group, Id = "pair" };
        Reject(() => selector.ConfigureFollow(new JsonObject()));
        Reject(() => selector.ConfigureFollow(JsonNode.Parse("""{"seed":[10,10,0]}""")!));
        Reject(() => selector.ConfigureFollow(JsonNode.Parse("""{"seed":[10,10,2]}""")!, [0,0,10,11]));
        Reject(() => watch.ConfigureFollow(JsonNode.Parse("""{"seed":[10,10,4]}""")!));
        selector.ConfigureFollow(JsonNode.Parse("""{"seed":[10,10,5],"confirmFrames":2}""")!);
        var follow = selector.Follow!;
        FollowProgram.Output Pair(int ms, params int[] xs)
        {
            var hits = new BlobSet();
            foreach (int x in xs) hits.Add(new(x,10,9));
            group.Update(hits, T(ms), 51, 21);
            return follow.UpdateGroup(group, T(ms), T(ms), 25, 10);
        }
        Check(Pair(5, 6, 14).State == "waiting" && follow.Snapshot()["objectId"] == null, "ambiguous seed");
        Check(Pair(10, 8, 20) == pending && Pair(15, 10, 26).Dx == -12, "select one ID");
        Check(Pair(20, 32) == lost && Pair(25, 14, 38) == pending, "no substitution");
        Check(Pair(30, 16, 44).Dx == -9 && follow.Snapshot()["recoveries"]!.GetValue<int>() == 1,
            "reconfirm same ID outside seed");
        Check(Pair(140, 10) == lost && Pair(145, 10) == lost, "expired ID never replaced");
        group.Reset();
        Check(Pair(150, 10) == lost && Pair(155, 10) == lost, "reset cannot change ID");
        group.Reset();
        follow = FollowProgram.Parse(JsonNode.Parse("""{"seed":[10,10,3],"confirmFrames":2}""")!, true);
        Check(Pair(200, 10, 30) == pending && Pair(205, 15, 25).Dx == -10, "approaching pair");
        Check(Pair(210, 20) == lost && group.Snapshot(T(210)).Count == 0, "exact overlap is ambiguous");
        Check(Pair(215, 15, 25) == pending && Pair(220, 10, 30).Dx == 5, "retain direction after overlap");
        group.Reset();
        follow = FollowProgram.Parse(JsonNode.Parse("""{"seed":[10,10,4]}""")!, true);
        Check(Pair(230, 10, 30, 14).State == "waiting", "no selection from truncated set");
        group.Reset();
        var pair = new BlobSet();
        pair.Add(new(10,10,9)); pair.Add(new(40,10,9));
        selector.ConfigureFollow(JsonNode.Parse("""{"seed":[10,10,4],"confirmFrames":2}""")!);
        now = Stopwatch.GetTimestamp();
        foreach (long at in new[] {now - T(5), now})
        {
            group.Update(pair, at, 51, 21);
            selector.Observe(null, at, 51, 21);
        }
        Check(!selector.Acts && selector.Follow!.Snapshot()["dx"]!.GetValue<double>() == -12, "selected group watch");
        group.Reset();
        selector.Observe(null);
        Check(selector.Follow!.Snapshot()["state"]!.GetValue<string>() == "lost", "stop on anchor loss");
        foreach (var bad in new[] { "0", "4", "1.5", "null", "true" })
            Reject(() => FollowProgram.Parse(JsonNode.Parse("{\"leadFrames\":" + bad + "}")!));
        var adaptive = FollowProgram.Parse(JsonNode.Parse("""{"leadFrames":2,"maxStepPx":64,"deadbandPx":0}""")!);
        FollowProgram.Output Motion(int ms, int x, int delay = 0, int limit = 30) =>
            adaptive.Update(new(x, 10, 99, 99, 6, limit, 100, 100), T(ms), T(ms + delay), x, 10);
        Check(Motion(0, 10) == pending && Motion(5, 15) == pending, "adaptive confirmation");
        foreach (var bad in new[] { """{"earlyLead":1}""", """{"earlyLead":true,"confirmFrames":2}""",
            """{"earlyLead":true,"leadFrames":2}""", """{"earlyLead":null}""" })
            Reject(() => FollowProgram.Parse(JsonNode.Parse(bad)!));
        var normal = FollowProgram.Parse(JsonNode.Parse("""{"confirmFrames":2,"leadFrames":2}""")!);
        normal.Update(new(10,10,10,10,1,30,100,100), T(1), T(1), 10, 10);
        Check(normal.Update(new(15,10,15,10,2,30,100,100), T(6), T(6), 15, 10) ==
            new FollowProgram.Output("following"), "default waits for three points before prediction");
        var quick = FollowProgram.Parse(JsonNode.Parse("""{"confirmFrames":2,"leadFrames":2,"earlyLead":true,"maxStepPx":24}""")!);
        FollowProgram.Output Quick(int ms, int x, int limit = 30) =>
            quick.Update(new(x, 10, 99, 99, 6, limit, 100, 100), T(ms), T(ms+1), x, 10);
        Check(Quick(1, 10) == pending && Quick(6, 15).Dx == 11, "two fresh samples include delay");
        Check(quick.Update(null, 0, 0, 0, 0) == lost && Quick(12, 90) == pending &&
            Quick(17, 85, 7).Dx == -7, "restart ignores old position and caps lead");
        Check(Quick(22, 80, 0).Dx == 0, "two-frame zero lead");
        Check(Motion(10, 20, 2) == new FollowProgram.Output("following", 12, 0), "include processing delay");
        Check(Motion(20, 30).Dx == 15, "adapt to cadence");
        Check(Motion(30, 20, 3, 8).Dx == -8, "reverse and cap");
        Check(Motion(40, 10).Dx == -10, "clip to crop");
        Check(adaptive.Update(null, 0, 0, 0, 0) == lost, "adaptive stop");
        Check(Motion(45, 90) == pending && Motion(50, 90) == pending && Motion(55, 90).Dx == 0,
            "no pre-loss velocity");
        Check(Motion(60, 91, 100) == lost, "adaptive stale");
        Check(Motion(70, 30) == pending && Motion(75, 35) == pending && Motion(80, 40, 1, 0).Dx == 0,
            "zero trackMs disables prediction");
        Check(lost.ApplyX(44, 31) == 44 && pending.ApplyX(44, 31) == 44 &&
            new FollowProgram.Output("following", 4).ApplyX(44, 31) == 35, "no rewind on delayed readback");
        Reject(() => FollowProgram.Parse(JsonNode.Parse("""{"alignPx":0}""")!));
        Reject(() => FollowProgram.Parse(JsonNode.Parse("""{"alignPx":257}""")!));
        var verify = FollowProgram.Parse(JsonNode.Parse("""{"alignPx":5,"confirmFrames":2}""")!);
        var changes = new List<bool>();
        verify.AlignmentChanged = changes.Add;
        long epoch = Stopwatch.GetTimestamp() - T(30);
        void ObserveAt(int ms, int x, int y) =>
            verify.Update(new(x,y,0,0,5), epoch + T(ms), epoch + T(ms), 0, 0);
        ObserveAt(0, 8, 0); ObserveAt(1, 8, 0); ObserveAt(2, 8, 0);
        Check(changes.Count == 0 && verify.Snapshot()["errorPx"]!.GetValue<double>() == 8, "forecast alone is not alignment");
        ObserveAt(3, 3, 4); ObserveAt(4, 4, 4); ObserveAt(5, 3, 4);
        Check(changes.Count == 0, "consecutive actual samples required");
        ObserveAt(6, 3, 4); ObserveAt(7, 0, 0);
        Check(verify.Snapshot()["aligned"]!.GetValue<bool>() && changes.Count == 1, "alignment edge only");
        ObserveAt(8, 6, 0); ObserveAt(9, 0, 0); ObserveAt(10, 0, 0);
        verify.Expire(epoch + T(110));
        Check(string.Join(",", changes) == "True,False,True,False" && !verify.Snapshot().ContainsKey("errorPx"),
            "drift and timeout invalidate alignment");
        Check(!program.Snapshot().ContainsKey("aligned"), "alignment disabled by default");
        Reject(() => FollowProgram.Parse(JsonNode.Parse("""{"maxDecisionMs":101}""")!));
        var budget = FollowProgram.Parse(JsonNode.Parse("""{"maxDecisionMs":5,"confirmFrames":2}""")!);
        FollowProgram.Output Delayed(int ms, int lag) =>
            budget.Update(new(7,0,7,0,6), T(ms), T(ms+lag), 0, 0);
        Check(Delayed(10, 4) == pending && Delayed(27, 4).Dx == 7, "slow cadence still accepts fresh samples");
        Check(Delayed(44, 5) == lost && Delayed(61, 2) == pending && Delayed(78, 1).Dx == 7,
            "late frame stops and requires reconfirmation");
        Check(budget.Snapshot()["lateObservations"]!.GetValue<long>() == 1, "late sample counted once");
        var limited = FollowProgram.Parse(JsonNode.Parse("""{"maxDecisionMs":5,"seed":[10,10,5]}""")!, true);
        group.Reset();
        group.Update(pair, T(500), 51, 21);
        limited.UpdateGroup(group, T(500), T(526), 25, 10);
        Check(!limited.Snapshot().ContainsKey("objectId") &&
            limited.Snapshot()["lateObservations"]!.GetValue<long>() == 1, "stale observations cannot pin ID");
        foreach (var invalid in new[] {
            """{"boundedGpu":true}""", """{"boundedGpu":1}""", """{"stages":[]}""",
            """{"stages":[{"withinPx":8,"holdMs":1,"stepPx":13}]}""",
            """{"stages":[{"withinPx":8,"holdMs":1,"stepPx":4,"then":["x"]}]}""",
            """{"stages":[{"withinPx":8,"holdMs":1,"stepPx":4},{"withinPx":9,"holdMs":1,"stepPx":2}]}""" })
            Reject(() => FollowProgram.Parse(JsonNode.Parse(invalid)!));
        var local = FollowProgram.Parse(JsonNode.Parse("""
            {"confirmFrames":2,"maxDecisionMs":5,"boundedGpu":true,
             "stages":[{"withinPx":10,"holdMs":10,"stepPx":8},{"withinPx":3,"holdMs":15,"stepPx":2}]}
            """)!);
        var events = new List<string>();
        local.Stages!.Changed = (stage, done) => events.Add($"{stage}/{done}");
        FollowProgram.Output Sample(int ms, int x, int delay = 0) =>
            local.Update(new(x,0,20,0,5), T(ms), T(ms+delay), 0, 0);
        Check(local.GpuDeadline(T(50)) == T(55) && program.GpuDeadline(T(50)) == 0, "optional GPU wait limit");
        Check(Sample(1, 1) == pending && Sample(5, 9).Dx == 8 && Sample(10, 12).Dx == 8,
            "first dwell interrupted");
        Check(Sample(15, 9).Dx == 8 && Sample(25, 8).Dx == 2, "step limit tightens");
        Sample(30, 2); Sample(40, 4); Sample(45, 2); Sample(55, 2);
        Check(!local.Stages.Complete, "drift restarts dwell");
        Sample(60, 2); Sample(65, 1);
        Check(local.Stages.Complete && events.Count == 2, "complete once");
        Sample(70, 7);
        Check(!local.Stages.Complete && local.Stages.Number == 2, "retain coarse alignment");
        Sample(75, 11);
        Check(local.Stages.Number == 1, "return to approach");
        Sample(80, 1); Sample(90, 1); Sample(95, 1);
        Check(Sample(110, 1, 5) == lost && local.Stages.Number == 1, "late observation resets stages");
        Check(string.Join(",", events) == "2/False,2/True,2/False,1/False,2/False,1/False", "transition-only events");
        foreach (int hz in new[] { 60, 120, 170, 240 }) Simulate(hz);
        Console.WriteLine("FOLLOW_PROGRAM_OK");
    }

    // Two observed frames between issuing a marker position and reading it back.
    // Same smooth trajectory and sample times for both controllers. A periodic
    // skipped frame tests sensitivity to irregular sample intervals.
    private static void Simulate(int hz)
    {
        var fixedTrack = new ColorTrack(10);
        var variableTrack = new ColorTrack(40);
        var fixedProgram = new FollowProgram(3, 24, 1);
        var variable = FollowProgram.Parse(JsonNode.Parse("""{"leadFrames":2,"maxStepPx":24}""")!);
        double[] fixedVisible = [160, 160], adjustedVisible = [160, 160];
        double[] fixedErrors = new double[1000], adjustedErrors = new double[1000];
        for (int i = 0; i < 1020; i++)
        {
            double seconds = (i + i / 73 + 0.06 * Math.Sin(i * 2.17)) / hz;
            long at = (long)(seconds * Stopwatch.Frequency);
            long now = at + Stopwatch.Frequency / 2000;
            int slot = i % 2;
            double x = Math.Round(160 + 110 * Math.Sin(seconds * 4));
            var hit = new ColorTrack.Blob(x, 28, 81);
            if (i >= 20)
            {
                fixedErrors[i-20] = Math.Abs(x - fixedVisible[slot]);
                adjustedErrors[i-20] = Math.Abs(x - adjustedVisible[slot]);
            }
            Advance(fixedTrack, fixedProgram, fixedVisible);
            Advance(variableTrack, variable, adjustedVisible);

            void Advance(ColorTrack track, FollowProgram program, double[] visible)
            {
                var estimate = track.Update(hit, at, 320, 72);
                var move = program.Update(estimate, at, now, visible[slot], 28);
                if (i >= 2 && (move.State != "following" || Math.Abs(move.Dx) > 24.00001))
                    throw new Exception("invalid simulated correction");
                visible[slot] = Math.Round(visible[slot] + move.Dx);
            }
        }
        Array.Sort(fixedErrors);
        Array.Sort(adjustedErrors);
        if (adjustedErrors[949] > 5) throw new Exception("adaptive tracking drift");
        Console.WriteLine($"Simulated {hz}Hz p50/p95 fixed={fixedErrors[499]}/{fixedErrors[949]}px adaptive={adjustedErrors[499]}/{adjustedErrors[949]}px");
    }
}
