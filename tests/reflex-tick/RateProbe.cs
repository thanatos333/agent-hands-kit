using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using DesktopAgent;

// --rate [seconds]: acquisition rate on the live desktop at the display's own refresh rate.
// Reads the Gray-coded marker with DXGI directly (no shadow path), one copy per acquired frame.
// - capture drops: desktop updates DXGI folded into one acquired frame (AccumulatedFrames - 1)
// - repeats: acquired frames whose marker had not changed (the update was elsewhere on the desktop)
// - gaps: submitted marker IDs never seen; gaps beyond capture drops were coalesced by the compositor
//   before they were ever shown (producer side), not lost by capture.
// Read-only: no input, no files.
internal sealed partial class FrameProbe
{
    internal static double RateSeconds = 10;

    internal static string Ranks(List<double> v)
    {
        if (v.Count == 0) return "n/a";
        v.Sort();
        double At(int p) => v[Math.Min(v.Count - 1, Math.Max(0, (v.Count * p + 99) / 100 - 1))];
        return $"{At(50):F3}/{At(95):F3}/{v[^1]:F3}";
    }

        /// <summary>Counts a false Acquire under its real cause.</summary>
        internal static void Tally(DxgiCapture.AcquireKind kind, ref int timeouts, ref int pointerOnly, ref int masked)
        {
            switch (kind)
            {
                case DxgiCapture.AcquireKind.Timeout: timeouts++; break;
                case DxgiCapture.AcquireKind.PointerOnly: pointerOnly++; break;
                case DxgiCapture.AcquireKind.Protected: masked++; break;
                default: throw new InvalidOperationException($"Acquire returned false with kind {kind}");
            }
        }

        void MeasureRate(Point origin, double refreshHz)
    {
        using var dx = new DxgiCapture();
        var intervals = new List<double>();
        var ages = new List<double>();
        int acquired = 0, timeouts = 0, unique = 0, repeat = 0, invalid = 0, first = 0, last = 0, pointerOnly = 0, masked = 0;
        long extra = 0, lastPresent = 0;
        var warm = Stopwatch.StartNew();
        while (warm.ElapsedMilliseconds < 250) try { dx.Acquire(20); } finally { dx.Release(); }
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < RateSeconds)
        {
            try
            {
                // Release runs in finally, as in WindowProbe. A false Acquire is a timeout, a cursor-only
                // update or protected content; the native layer says which (REVIEW.md low 14).
                if (!dx.Acquire(20)) { Tally(dx.LastAcquire(), ref timeouts, ref pointerOnly, ref masked); continue; }
                var (present, accumulated) = dx.FrameTiming();
                acquired++;
                if (lastPresent != 0)
                {
                    intervals.Add(Stopwatch.GetElapsedTime(lastPresent, present).TotalMilliseconds);
                    if (accumulated > 1) extra += accumulated - 1;
                }
                lastPresent = present;
                using var image = dx.Copy(origin.X, origin.Y, Bits * Cell, Cell * 2);
                ages.Add(Stopwatch.GetElapsedTime(present).TotalMilliseconds);
                int current = Decode(image);
                if (current <= 0 || current < last) { invalid++; continue; }
                if (current == last) { repeat++; continue; }
                if (first == 0) first = current;
                last = current;
                unique++;
            }
            finally { dx.Release(); }
        }
        double seconds = clock.Elapsed.TotalSeconds;
        if (unique < 2) throw new InvalidOperationException($"marker not observed (invalid={invalid})");
        int gaps = last - first + 1 - unique;
        double period = 1000.0 / refreshHz;
        int late = intervals.FindAll(ms => ms > period * 1.5).Count;
        Console.WriteLine($"RATE refresh={refreshHz}Hz seconds={seconds:F2} acquired={acquired} rate={acquired / seconds:F1}Hz " +
            $"uniqueMarker={unique} markerRate={unique / seconds:F1}Hz gaps={gaps} captureDrops={extra} repeats={repeat} " +
            $"invalid={invalid} timeouts={timeouts} pointerOnly={pointerOnly} protected={masked} intervalsOver1.5x={late}");
        Console.WriteLine($"RATE present-interval p50/p95/max={Ranks(intervals)}ms present-to-copy p50/p95/max={Ranks(ages)}ms " +
            $"over5={ages.FindAll(ms => ms > 5).Count}");
    }
}
