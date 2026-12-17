using DesktopAgent;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;

// follow.input (A2): a non-shadow follow watch hands its corrections to the plan
// scheduler as relative mouse moves, in order; a shadow watch never sends input.
internal static class FollowInputTests
{
    internal static void Run()
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
        }
        static void Reject(Action action, string name)
        {
            try { action(); }
            catch (AgentError ex) when (ex.Code == "BAD_ARGUMENT") { return; }
            throw new InvalidOperationException("accepted: " + name);
        }
        static JsonNode J(string s) => JsonNode.Parse(s)!;

        // --- configuration: opt-in only on non-shadow watches, gain required
        Reject(() => new WatchOps.Watch { Shadow = true, Track = new(0) }
            .ConfigureFollow(J("""{"input":{"gain":1}}""")), "shadow with input");
        Reject(() => new WatchOps.Watch { Track = new(0), RequireHwnd = 1 }
            .ConfigureFollow(J("""{"confirmFrames":2}""")), "acting without input");
        Reject(() => new WatchOps.Watch { Track = new(0) }
            .ConfigureFollow(J("""{"input":{"gain":1}}""")), "acting without requireHwnd");
        foreach (var bad in new[] { """{}""", """{"gain":0}""", """{"gain":9}""", """{"gain":"1"}""",
                     """{"gain":1,"maxCounts":0}""", """{"gain":1,"speed":2}""" })
            Reject(() => FollowInput.Parse(J(bad)), bad);
        Reject(() => FollowProgram.Parse(J("""{"input":{"gain":1}}""")), "parse without acting");
        Check(FollowProgram.Parse(J("""{"input":{"gain":0.5}}"""), acting: true).Input!.MaxCounts == 64, "default maxCounts");

        // --- arithmetic: gain, carried fractions, clamp, reset on loss
        var arith = new FollowInput(0.5, 4);
        Check(arith.Next(new("following", 3, -3)) == (2, -2), "round half away");
        Check(arith.Next(new("following", 3, -3)) == (1, -1), "carry fraction");
        Check(arith.Next(new("following", 20, 0)) == (4, 0), "clamp to maxCounts");
        Check(arith.Next(new("following")) == null, "deadband sends nothing");
        Check(arith.Next(new("lost")) == null && arith.Next(new("following", 1, 1)) == (1, 1), "loss resets carry");
        Check(arith.Next(new("confirming", 9, 9)) == null, "no move before confirmation");

        // --- scheduler: moves leave in queue order; superseded and blocked moves are not sent
        var trace = new ConcurrentQueue<string>();
        PlanScheduler? plans = null;
        int nested = 0;
        plans = new PlanScheduler(k => trace.Enqueue("+" + k), k => trace.Enqueue("-" + k),
            (_, origin, reason) => trace.Enqueue(origin + "/" + (reason ?? "superseded")),
            (dx, dy) =>
            {
                trace.Enqueue($"m{dx},{dy}");
                // Re-entrant on the worker (the lock is held): queue two more moves before
                // the worker looks again, so the first of them is replaced unsent.
                if (Interlocked.Exchange(ref nested, 0) == 1)
                {
                    plans!.Move(7, 7, () => null, r => trace.Enqueue("done7:" + (r ?? "sent")));
                    plans!.Move(8, 8, () => null, r => trace.Enqueue("done8:" + (r ?? "sent")));
                }
            });
        using (plans)
        {
            string Next()
            {
                if (!SpinWait.SpinUntil(() => !trace.IsEmpty, 2000) || !trace.TryDequeue(out var item))
                    throw new InvalidOperationException("scheduler sent nothing");
                return item;
            }
            void Expect(params string[] items)
            {
                foreach (var e in items)
                {
                    var got = Next();
                    if (got != e) throw new InvalidOperationException($"expected {e}, got {got}, remaining {string.Join(",", trace)}");
                }
            }
            plans.Move(1, 2, () => null, r => trace.Enqueue("done1:" + (r ?? "sent")));
            Expect("m1,2", "done1:sent");
            plans.Move(-3, 4, () => null, r => trace.Enqueue("done2:" + (r ?? "sent")));
            Expect("m-3,4", "done2:sent");
            plans.Move(5, 5, () => "WINDOW_NOT_FOREGROUND", r => trace.Enqueue("done3:" + (r ?? "sent")));
            Expect("done3:WINDOW_NOT_FOREGROUND");
            Volatile.Write(ref nested, 1);
            plans.Move(6, 6, () => null, r => trace.Enqueue("done6:" + (r ?? "sent")));
            Expect("m6,6", "done7:superseded", "done6:sent", "m8,8", "done8:sent");
            // A key plan still runs beside the mouse path.
            plans.Start([new("a", 5, 0)], 0, false, "keys", () => null);
            Expect("+a", "-a");
            Check(trace.IsEmpty, "nothing extra sent");
        }

        // --- watch wiring: corrections of a non-shadow follow reach the scheduler in order
        var moves = new ConcurrentQueue<(int, int)>();
        using var sink = new PlanScheduler(_ => { }, _ => { }, (_, _, _) => { }, (dx, dy) => moves.Enqueue((dx, dy)));
        long T(int ms) => Stopwatch.Frequency * ms / 1000;
        var acting = new WatchOps.Watch { Track = new(0), RequireHwnd = 1, Id = "acting", Input = sink, InputBlocked = () => null };
        acting.ConfigureFollow(J("""{"confirmFrames":2,"maxStepPx":12,"input":{"gain":1,"maxCounts":32}}"""));
        Check(acting.Acts, "an input follow is an acting watch");
        long now = Stopwatch.GetTimestamp();
        int[] xs = [20, 20, 18, 16, 14];
        var expected = new (int, int)[] { (10, 0), (8, 0), (6, 0), (4, 0) };
        int count = 0;
        for (int i = 0; i < xs.Length; i++)
        {
            acting.Observe(new(xs[i], 10, 30), now - T(5 * (xs.Length - 1 - i)), 21, 21);
            if (i == 0) { Thread.Sleep(20); Check(moves.IsEmpty, "no move while confirming"); continue; }
            Check(SpinWait.SpinUntil(() => moves.Count > count, 2000), "move reached scheduler");
            count++;
        }
        var sent = moves.ToArray();
        Check(sent.SequenceEqual(expected), "moves in order: " + string.Join(" ", sent));
        acting.Observe(null);
        Thread.Sleep(30);
        Check(moves.Count == expected.Length, "loss sends nothing");
        var snap = acting.Follow!.Snapshot()["input"]!.AsObject();
        Check(snap["sent"]!.GetValue<long>() == 4 && snap["totalDx"]!.GetValue<long>() == 28, "input snapshot");

        // --- shadow: the same observations never send input, even with a scheduler attached
        var shadowMoves = 0;
        using var guard = new PlanScheduler(_ => { }, _ => { }, (_, _, _) => { }, (_, _) => Interlocked.Increment(ref shadowMoves));
        var shadow = new WatchOps.Watch { Shadow = true, Track = new(0), Id = "shadow", Input = guard, InputBlocked = () => null };
        shadow.ConfigureFollow(J("""{"confirmFrames":2,"maxStepPx":12}"""));
        now = Stopwatch.GetTimestamp();
        for (int i = 0; i < xs.Length; i++) shadow.Observe(new(xs[i], 10, 30), now - T(5 * (xs.Length - 1 - i)), 21, 21);
        Thread.Sleep(50);
        Check(!shadow.Acts && shadowMoves == 0, "shadow sends no input");
        Check(shadow.Follow!.Snapshot()["dx"]!.GetValue<double>() == 4, "shadow still computes the correction");

        // --- blocked gate: corrections are counted, nothing is sent
        var blockedMoves = 0;
        using var gate = new PlanScheduler(_ => { }, _ => { }, (_, _, _) => { }, (_, _) => Interlocked.Increment(ref blockedMoves));
        var held = new WatchOps.Watch { Track = new(0), RequireHwnd = 1, Id = "held", Input = gate, InputBlocked = () => "DESKTOP_LEASED:other" };
        held.ConfigureFollow(J("""{"confirmFrames":2,"input":{"gain":1}}"""));
        now = Stopwatch.GetTimestamp();
        held.Observe(new(20, 10, 30), now - T(5), 21, 21);
        held.Observe(new(20, 10, 30), now, 21, 21);
        var heldSnap = held.Follow!.Input!;
        Check(SpinWait.SpinUntil(() => Interlocked.Read(ref heldSnap.Blocked) == 1, 2000) && blockedMoves == 0, "blocked gate sends nothing");
        Check(held.Follow!.Snapshot()["input"]!["lastBlock"]!.GetValue<string>() == "DESKTOP_LEASED:other", "block reason visible");

        Console.WriteLine("FOLLOW_INPUT_OK");
    }
}
