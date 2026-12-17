using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

// Classifies slow frames of a live probe: time the thread actually ran (cycle
// counter), GC pause, JIT compilation, and the rest (waiting on the driver or
// preempted by the scheduler).
internal sealed class SpikeDiag
{
    [DllImport("kernel32.dll")] private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();

    private static double _cyclesPerMs;
    private ulong _cycles;
    private TimeSpan _gc, _jit;
    private long _methods;
    private int _gen0, _gen2;
    internal readonly List<string> Slow = new();
    internal int Gc, Jit, Preempt, Busy;

    private static ulong Cycles() { QueryThreadCycleTime(GetCurrentThread(), out var c); return c; }

    internal static void Calibrate()
    {
        if (_cyclesPerMs > 0) return;
        ulong c0 = Cycles();
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalMilliseconds < 30) { }
        _cyclesPerMs = (Cycles() - c0) / sw.Elapsed.TotalMilliseconds;
    }

    internal void Begin()
    {
        _cycles = Cycles();
        _gc = GC.GetTotalPauseDuration();
        _jit = System.Runtime.JitInfo.GetCompilationTime();
        _methods = System.Runtime.JitInfo.GetCompiledMethodCount();
        _gen0 = GC.CollectionCount(0);
        _gen2 = GC.CollectionCount(2);
    }

    internal void End(int index, double wallMs, string phases)
    {
        if (wallMs <= 5) return;
        double ran = (Cycles() - _cycles) / _cyclesPerMs;
        double gc = (GC.GetTotalPauseDuration() - _gc).TotalMilliseconds;
        double jit = (System.Runtime.JitInfo.GetCompilationTime() - _jit).TotalMilliseconds;
        long methods = System.Runtime.JitInfo.GetCompiledMethodCount() - _methods;
        int gens = GC.CollectionCount(0) - _gen0, full = GC.CollectionCount(2) - _gen2;
        string cause = gc >= 1 ? "gc" : jit >= 1 ? "jit" : wallMs - ran >= 2 ? "preempt" : "busy";
        switch (cause) { case "gc": Gc++; break; case "jit": Jit++; break; case "preempt": Preempt++; break; default: Busy++; break; }
        Slow.Add($"SLOW i={index} wall={wallMs:F3} ran={ran:F3} gc={gc:F3}({gens}/{full}) jit={jit:F3}({methods}) cause={cause} {phases}");
    }

    internal static string Stats(List<double> loop)
    {
        if (Environment.GetEnvironmentVariable("AHK_PROBE_DUMP") is { Length: > 0 } dump)
            System.IO.File.AppendAllLines(dump, loop.ConvertAll(v => v.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)));
        var all = new List<double>(loop);
        var after = loop.Count > 1 ? loop.GetRange(1, loop.Count - 1) : new List<double>();
        all.Sort();
        after.Sort();
        double P(List<double> v, double q) => v.Count == 0 ? 0 : v[Math.Min(v.Count - 1, (int)Math.Ceiling(q * v.Count) - 1)];
        return $"LOOPSTATS n={all.Count} p50={P(all, 0.5):F3} p95={P(all, 0.95):F3} max={all[^1]:F3} over5={all.FindAll(v => v > 5).Count} " +
               $"first={loop[0]:F3} maxAfterFirst={(after.Count > 0 ? after[^1] : 0):F3} over5AfterFirst={after.FindAll(v => v > 5).Count}";
    }
}
