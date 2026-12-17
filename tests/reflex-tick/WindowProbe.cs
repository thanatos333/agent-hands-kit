using DesktopAgent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

// Read-only observations of an existing foreground client. No pixels leave the process.
internal static class WindowProbe
{
    private static string Ranks(List<double> samples)
    {
        if (samples.Count == 0) return "n/a";
        samples.Sort();
        double At(int p) => samples[(samples.Count * p - 1) / 100];
        return $"{At(50):F3}/{At(95):F3}/{At(99):F3}";
    }

    internal static void Run(long hwnd, uint pid)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var client = Anchor.ClientRect(hwnd) ?? throw new Exception("window unavailable");
        void Check()
        {
            NativeMethods.GetWindowThreadProcessId((nint)hwnd, out uint current);
            if (current != pid || NativeMethods.GetForegroundWindow() != (nint)hwnd ||
                Anchor.ClientRect(hwnd) != client || System.IO.File.Exists(Server.StopPath))
                throw new Exception("foreground, window geometry, PID or STOP changed");
        }
        Check();
        using var dx = new DxgiCapture();
        int w = Math.Min(1280, client.W), h = Math.Min(720, client.H);
        int[] r = [client.X + (client.W - w)/2, client.Y + (client.H - h)/2, w, h];
        if (!dx.Bounds.Contains(new Rectangle(r[0],r[1],w,h))) throw new Exception("outside primary display");
        var d = new WatchOps.Detector { Kind = "color", Color = "#FFFFFF", Tol = 12 };
        var times = new List<double>(1500);
        var ages = new List<double>(1500);
        var intervals = new List<double>(1500);
        long last = 0, skipped = 0;
        int validated = 0, changes = 0, idle = 0;
        double previous = -1;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < 5)
        {
            Check();
            try
            {
                if (!dx.Acquire(16)) { idle++; continue; }
                long start = Stopwatch.GetTimestamp();
                Check();
                double score = dx.ColorScore(r, d.Color, d.Tol);
                long end = Stopwatch.GetTimestamp();
                times.Add(Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
                var (present, accumulated) = dx.FrameTiming();
                if (present <= last || present > end) throw new Exception("invalid DXGI presentation clock");
                if (last != 0)
                {
                    intervals.Add(Stopwatch.GetElapsedTime(last, present).TotalMilliseconds);
                    if (accumulated > 1) skipped += accumulated - 1;
                }
                last = present;
                ages.Add(Stopwatch.GetElapsedTime(present, end).TotalMilliseconds);
                if (previous >= 0 && previous != score) changes++;
                previous = score;
                if (times.Count % 10 == 1)
                {
                    using var image = dx.Copy(r[0],r[1],w,h);
                    if (score != WatchOps.Score(d,image)) throw new Exception("CPU/GPU mismatch");
                    validated++;
                }
            }
            finally { dx.Release(); }
        }
        clock.Stop();
        int n = times.Count;
        if (n == 0) throw new Exception("no desktop updates");
        Console.WriteLine($"DXGI present-score p50/p95/p99={Ranks(ages)}ms over5={ages.FindAll(t=>t>5).Count} present intervals={Ranks(intervals)}ms skippedAfterFirst={skipped}");
        Console.WriteLine($"client={client.W}x{client.H} region={w}x{h} frames={n} updates={n/clock.Elapsed.TotalSeconds:F1}Hz idle={idle} scoreChanges={changes} CPUchecks={validated} acquire-score p50/p95/p99={Ranks(times)}ms over5={times.FindAll(t=>t>5).Count}");
        Console.WriteLine("WINDOW_PROBE_OK");
    }
}
