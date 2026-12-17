using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using DesktopAgent;

internal static class ResourceProbe
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("ahk_dxgi.dll")]
    private static extern int ahkVideoMemory(out ulong local, out ulong nonlocal);

    private static void Memory(string label)
    {
        Marshal.ThrowExceptionForHR(ahkVideoMemory(out ulong local, out ulong shared));
        using var p = Process.GetCurrentProcess();
        const double MiB = 1048576;
        Console.WriteLine($"{label} MiB working={p.WorkingSet64/MiB:F2} private={p.PrivateMemorySize64/MiB:F2} managed={GC.GetTotalMemory(false)/MiB:F2} localGPU={local/MiB:F2} nonlocalGPU={shared/MiB:F2}");
    }

    private static void Measure(string label, int frames, Action work)
    {
        for (int i = 0; i < 12; i++) work();
        using var p = Process.GetCurrentProcess();
        var elapsed = new double[frames];
        TimeSpan cpu = p.TotalProcessorTime;
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < frames; i++)
        {
            long start = Stopwatch.GetTimestamp();
            work();
            elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        p.Refresh();
        double cpuMs = (p.TotalProcessorTime - cpu).TotalMilliseconds / frames;
        Array.Sort(elapsed);
        Console.WriteLine($"{label} n={frames} cpuMs/frame={cpuMs:F3} p50/p95={elapsed[(frames-1)/2]:F3}/{elapsed[(frames*95-1)/100]:F3}ms allocated={allocated/frames}B/frame");
        Memory(label);
    }

    internal static void Run()
    {
        Memory("start");
        using (var p = Process.GetCurrentProcess())
        {
            TimeSpan cpu = p.TotalProcessorTime;
            Thread.Sleep(1000);
            p.Refresh();
            Console.WriteLine($"Idle process CPU={(p.TotalProcessorTime-cpu).TotalMilliseconds:F2}ms/1s");
        }
        var d = new WatchOps.Detector { Kind = "color", Color = "#00FF00", Tol = 0 };
        using (var image = new Bitmap(1920, 1080))
        {
            using (var g = Graphics.FromImage(image)) g.FillRectangle(Brushes.Lime, 99, 20, 9, 9);
            Memory("bitmap");
            Measure("cpu-track", 300, () =>
            {
                var value = WatchOps.Score(d, image, true, out var point);
                if (point != new ColorTrack.Blob(103,24,81) || value != 81d/(1920*1080))
                    throw new Exception("CPU reference mismatch");
            });
        }
        using (var dx = new DxgiCapture())
        {
            Memory("dxgi");
            var clock = Stopwatch.StartNew();
            while (!dx.Acquire(50))
            {
                dx.Release();
                if (clock.ElapsedMilliseconds > 3000) throw new Exception("no desktop image");
            }
            try
            {
                int[] large = [0,0,Math.Min(1920,dx.Bounds.Width),Math.Min(1080,dx.Bounds.Height)];
                int[] small = [0,0,320,72];
                Console.WriteLine($"GPU region {large[2]}x{large[3]}");
                Measure("gpu-count", 150, () => dx.ColorScore(large, d.Color, 0));
                void Both(int[] r)
                {
                    var score = dx.TrackScore(r,d.Color,0,out _);
                    double count = dx.ColorScore(r,d.Color,0);
                    if (score != count && !(score == null && count*r[2]*r[3] > 4096))
                        throw new Exception("GPU score mismatch");
                }
                Measure("gpu-both", 150, () => Both(large));
                Measure("gpu-small", 150, () => Both(small));
                Both(large);
            }
            finally { dx.Release(); }
        }
        Thread.Sleep(300);
        Memory("released");
        Console.WriteLine("RESOURCE_PROBE_OK");
    }
}
