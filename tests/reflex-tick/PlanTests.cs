using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using DesktopAgent;

internal static class PlanTests
{
    internal static void Run()
    {
        // Match the timer resolution requested at server startup.
        bool raised = NativeMethods.timeBeginPeriod(1) == 0;
        try { RunWorker(); }
        finally { if (raised) NativeMethods.timeEndPeriod(1); }
    }

    private static void RunWorker()
    {
        var trace = new ConcurrentQueue<string>();
        var workers = new ConcurrentDictionary<int, bool>();
        int failUp = 0;
        long released = 0;
        void Send(string action)
        {
            if (action == "-walk") Volatile.Write(ref released, Stopwatch.GetTimestamp());
            workers.TryAdd(Environment.CurrentManagedThreadId, true);
            trace.Enqueue(action);
        }
        using var plans = new PlanScheduler(
            k => { if (k == "error") throw new InvalidOperationException("test"); Send("+" + k); },
            k => { if (Interlocked.Exchange(ref failUp, 0) != 0) throw new InvalidOperationException("test"); Send("-" + k); },
            (_, origin, reason) => trace.Enqueue(origin + "/" + (reason ?? "superseded")));
        void Expect(string expected)
        {
            if (!SpinWait.SpinUntil(() => !trace.IsEmpty, 2000) || !trace.TryDequeue(out var actual) || actual != expected)
                throw new InvalidOperationException($"expected {expected}, remaining {string.Join(",", trace)}");
        }
        static string? Allow() => null;
        plans.Start([new("late", 10, 9000)], 0, false, "old", Allow);
        plans.Start([new("b", 20, 20), new("a", 20, 0)], 0, false, "new", Allow);
        Expect("old/superseded");
        Expect("+a"); Expect("-a"); Expect("+b"); Expect("-b");
        plans.Start([new("x", 100, 0)], 0, false, "first", Allow);
        Expect("+x");
        plans.Start([new("x", 500, 0), new("y", 10, 140)], 0, false, "second", Allow);
        Expect("+x"); Expect("+y"); Expect("-y");
        if (workers.Count != 1 || plans.Held().Single() != "x") throw new Exception("worker or key ownership");
        if (plans.ReleaseAll() != 1) throw new Exception("release count");
        Expect("-x");
        plans.Start([new("a", 5000, 0)], 0, false, "hold", Allow);
        Expect("+a");
        plans.Start([new("b", 20, 0)], 0, true, "cancel", Allow);
        Expect("-a"); Expect("+b"); Expect("-b");
        int gates = 0;
        plans.Start([new("a", 30, 0), new("b", 10, 10), new("c", 10, 20)], 0, false, "guard",
            () => ++gates == 1 ? null : "stopped");
        Expect("+a"); Expect("guard/stopped"); Expect("-a");
        if (gates != 2) throw new Exception("gate recheck");
        plans.Start([new("error", 10, 0)], 0, false, "exception", Allow);
        Expect("exception/key down: test");
        failUp = 1;
        plans.Start([new("retry", 10, 0)], 0, false, "retry", Allow);
        Expect("+retry"); Expect("retry/key up: test"); Expect("-retry");
        plans.Start([new("late", 10, 0)], 5000, false, "delay", Allow);
        plans.ReleaseAll();
        Expect("delay/superseded");
        long gen = plans.Start([new("a", 10, 5), new("b", 10, 15)], 5, false,
            "watch:test", Allow, Stopwatch.GetTimestamp());
        Expect("+a"); Expect("-a"); Expect("+b"); Expect("-b");
        var sent = plans.LastWatchDispatch;
        if (sent == null || sent.Generation != gen || sent.RequestedDelayMs != 10 || sent.CaptureToSendMs < 9.9)
            throw new Exception("first successful down timing");
        plans.Start([new("a", 10, 0)], 0, false, "denied", () => "locked", Stopwatch.GetTimestamp());
        Expect("denied/locked");
        if (plans.LastWatchDispatch != sent) throw new Exception("blocked dispatch recorded");
        int offset = 0;
        var guard = WatchOps.CursorGuard(5, () => Volatile.Read(ref offset) switch
        {
            0 => new System.Drawing.Point(-20, 10),
            1 => new System.Drawing.Point(-17, 13),
            2 => new System.Drawing.Point(-17, 14),
            _ => null
        });
        offset = 1;
        if (guard() != null) throw new Exception("pointer tolerance");
        offset = 2;
        plans.Start([new("later", 100, 5000)], 0, false, "waiting", guard, monitor: guard);
        Expect("waiting/pointer takeover");
        offset = 0;
        plans.Start([new("a", 5000, 0), new("b", 5000, 0), new("late", 10, 4500)],
            0, false, "group", guard, monitor: guard);
        Expect("+a"); Expect("+b");
        Volatile.Write(ref offset, 3);
        Expect("group/cursor unavailable"); Expect("-a"); Expect("-b");
        plans.Start([new("a", 5000, 0)], 0, false, "monitored", Allow, monitor: Allow);
        Expect("+a");
        plans.Start([new("b", 10, 0)], 0, false, "normal", Allow);
        Expect("-a"); Expect("+b"); Expect("-b");
        var latency = new double[30];
        for (int trial = 0; trial < latency.Length; trial++)
        {
            Volatile.Write(ref offset, 0);
            plans.Start([new("walk", 5000, 0)], 0, false, "walk", guard, monitor: guard);
            Expect("+walk");
            long start = Stopwatch.GetTimestamp();
            Volatile.Write(ref offset, 2);
            Expect("walk/pointer takeover"); Expect("-walk");
            latency[trial] = Stopwatch.GetElapsedTime(start, Volatile.Read(ref released)).TotalMilliseconds;
        }
        Array.Sort(latency);
        Console.WriteLine($"Simulated takeover to release callback p50={latency[14]:F2} p95={latency[28]:F2}ms");
        if (plans.Held().Length != 0 || !trace.IsEmpty) throw new Exception("plan cleanup");
        Console.WriteLine("PLAN_SCHEDULER_OK");
    }
}
