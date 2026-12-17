using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using DesktopAgent;

// --move-dispatch: the "send" segment of a follow correction, without sending input.
// Times PlanScheduler.Move (called on the decision thread) to the move callback on the plan
// thread, which in production calls SendInput. The callback only records a timestamp.
internal static class MoveDispatchProbe
{
    internal static void Run(int count = 1000)
    {
        long queued = 0;
        var samples = new List<double>(count);
        int superseded = 0, blocked = 0;
        using var ready = new AutoResetEvent(false);
        using var plans = new PlanScheduler(_ => throw new InvalidOperationException("no keys"), _ => { },
            (_, _, _) => { }, (dx, dy) =>
            {
                samples.Add(Stopwatch.GetElapsedTime(Interlocked.Read(ref queued)).TotalMilliseconds);
                ready.Set();
            });
        var decision = new Thread(() =>
        {
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; // the watcher thread's priority
            for (int i = 0; i < count; i++)
            {
                Thread.Sleep(5); // about one 170 Hz frame between decisions
                Interlocked.Exchange(ref queued, Stopwatch.GetTimestamp());
                plans.Move(1, 0, () => null, reason =>
                {
                    if (reason == PlanScheduler.Superseded) superseded++;
                    else if (reason != null) blocked++;
                });
                if (!ready.WaitOne(500)) throw new TimeoutException("move not dispatched");
            }
        });
        decision.Start();
        decision.Join();
        if (samples.Count != count || blocked != 0) throw new Exception($"moves={samples.Count} blocked={blocked}");
        Console.WriteLine($"MOVE_DISPATCH n={count} queue-to-send p50/p95/max={FrameProbe.Ranks(samples)}ms " +
            $"over1={samples.FindAll(ms => ms > 1).Count} over5={samples.FindAll(ms => ms > 5).Count} superseded={superseded}");
    }
}
