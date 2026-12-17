using DesktopAgent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

// Read-only observations of an existing foreground client. No pixels leave the process.
// --observe-window <hwnd> <pid> [seconds]: the default 5 s run stops when the window loses the
// foreground. Longer runs (continuous measurement during play) pause while another window is in
// front and print one WINDOW line per 10 s; a PID, geometry or STOP change still ends the run.
internal static class WindowProbe
{
    private static string Ranks(List<double> samples)
    {
        if (samples.Count == 0) return "n/a";
        samples.Sort();
        double At(int p) => samples[Math.Max(0, (samples.Count * p - 1) / 100)];
        return $"{At(50):F3}/{At(95):F3}/{At(99):F3}";
    }

    private sealed class Window
    {
        internal readonly List<double> Times = new(1800), Ages = new(1800), Intervals = new(1800);
        internal long Skipped;
        internal int Idle, Paused;
        internal double Seconds;
    }

    private static string Line(string label, Window w)
    {
        int n = w.Times.Count;
        int over = w.Times.FindAll(t => t > 5).Count, overAge = w.Ages.FindAll(t => t > 5).Count;
        double active = Math.Max(0.001, w.Seconds);
        string ages = Ranks(w.Ages), times = Ranks(w.Times), intervals = Ranks(w.Intervals);
        return $"{label} frames={n} updates={n / active:F1}Hz active={active:F1}s paused={w.Paused} idle={w.Idle} " +
            $"acquire-score p50/p95/p99={times}ms over5={over} present-score p50/p95/p99={ages}ms over5={overAge} " +
            $"present-interval p50/p95/p99={intervals}ms skippedAfterFirst={w.Skipped}";
    }

    internal static void Run(long hwnd, uint pid, double seconds = 5)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        bool continuous = seconds > 5;
        var client = Anchor.ClientRect(hwnd) ?? throw new Exception("window unavailable");
        bool Check()
        {
            NativeMethods.GetWindowThreadProcessId((nint)hwnd, out uint current);
            if (current != pid || Anchor.ClientRect(hwnd) != client || System.IO.File.Exists(Server.StopPath))
                throw new Exception("window geometry, PID or STOP changed");
            bool front = NativeMethods.GetForegroundWindow() == (nint)hwnd;
            if (!front && !continuous) throw new Exception("foreground changed");
            return front;
        }
        if (!Check()) throw new Exception("window is not in the foreground");
        using var dx = new DxgiCapture();
        int w = Math.Min(1280, client.W), h = Math.Min(720, client.H);
        int[] r = [client.X + (client.W - w)/2, client.Y + (client.H - h)/2, w, h];
        if (!dx.Bounds.Contains(new Rectangle(r[0],r[1],w,h))) throw new Exception("outside primary display");
        var d = new WatchOps.Detector { Kind = "color", Color = "#FFFFFF", Tol = 12 };
        var total = new Window();
        var slice = new Window();
        long last = 0;
        int validated = 0, changes = 0, index = 0;
        double previous = -1, sliceStart = 0;
        var clock = Stopwatch.StartNew();
        var activeClock = new Stopwatch();
        void Add(Window into, double time, double age, double? interval, long skipped)
        {
            into.Times.Add(time); into.Ages.Add(age);
            if (interval is double i) into.Intervals.Add(i);
            into.Skipped += skipped;
        }
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            if (continuous && clock.Elapsed.TotalSeconds - sliceStart >= 10)
            {
                slice.Seconds = activeClock.Elapsed.TotalSeconds - total.Seconds;
                total.Seconds += slice.Seconds;
                Console.WriteLine(Line($"WINDOW #{++index} t={clock.Elapsed.TotalSeconds:F0}s", slice));
                slice = new Window();
                sliceStart = clock.Elapsed.TotalSeconds;
            }
            if (!Check())
            {
                activeClock.Stop();
                slice.Paused++; total.Paused++;
                last = 0;
                System.Threading.Thread.Sleep(50);
                continue;
            }
            activeClock.Start();
            try
            {
                if (!dx.Acquire(16)) { slice.Idle++; total.Idle++; continue; }
                long start = Stopwatch.GetTimestamp();
                if (!Check()) continue;
                double score = dx.ColorScore(r, d.Color, d.Tol);
                long end = Stopwatch.GetTimestamp();
                var (present, accumulated) = dx.FrameTiming();
                if (present == 0) continue; // pointer-only update
                if (present <= last || present > end) throw new Exception("invalid DXGI presentation clock");
                double? interval = last != 0 ? Stopwatch.GetElapsedTime(last, present).TotalMilliseconds : null;
                long skipped = last != 0 && accumulated > 1 ? accumulated - 1 : 0;
                last = present;
                double time = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
                double age = Stopwatch.GetElapsedTime(present, end).TotalMilliseconds;
                Add(total, time, age, interval, skipped);
                if (continuous) Add(slice, time, age, interval, skipped);
                if (previous >= 0 && previous != score) changes++;
                previous = score;
                if (total.Times.Count % 10 == 1)
                {
                    using var image = dx.Copy(r[0],r[1],w,h);
                    if (score != WatchOps.Score(d,image)) throw new Exception("CPU/GPU mismatch");
                    validated++;
                }
            }
            finally { dx.Release(); }
        }
        clock.Stop();
        activeClock.Stop();
        if (continuous && slice.Times.Count > 0)
        {
            slice.Seconds = activeClock.Elapsed.TotalSeconds - total.Seconds;
            Console.WriteLine(Line($"WINDOW #{++index} t={clock.Elapsed.TotalSeconds:F0}s", slice));
        }
        total.Seconds = activeClock.Elapsed.TotalSeconds;
        int n = total.Times.Count;
        if (n == 0) throw new Exception("no desktop updates");
        Console.WriteLine($"client={client.W}x{client.H} region={w}x{h} seconds={clock.Elapsed.TotalSeconds:F1} scoreChanges={changes} CPUchecks={validated}");
        Console.WriteLine(Line("TOTAL", total));
        Console.WriteLine("WINDOW_PROBE_OK");
    }
}
