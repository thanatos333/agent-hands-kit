using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using DesktopAgent;

internal static class ResourceProbe
{
    internal static void CheckCrops(DxgiCapture dx, int x, int y)
    {
        // Compare shifted crops against one immutable frame, even when the
        // desktop is busy. Never print pixel values or retain the image.
        using var full = dx.Copy(x,y,320,72);
        int differences = 0;
        foreach (int offset in new[] { 0, 1, 8, 72, 160 })
        {
            dx.Prefetch([x,y,160,72]);
            dx.TrackScore([x,y,320,72], "#00FF00", 0, out _);
            using var part = dx.Copy(x+offset,y,160,72);
            for (int row = 0; row < 72; row++)
            for (int col = 0; col < 160; col++)
            {
                var expected = full.GetPixel(col+offset,row);
                if (expected != part.GetPixel(col,row)) throw new Exception("wrong staged crop");
                if (expected != full.GetPixel(col,row)) differences++;
            }
        }
        Console.WriteLine(differences == 0 ? "CROP_CHECK_SKIPPED uniform region" : "CROP_CHECK_OK pixels=57600");
    }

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

    internal static void CpuRegions()
    {
        const int w = 1920, h = 1080;
        byte[] pixels = new byte[w*h*4];
        foreach (int side in new[] { 0, 9, 64, 65, 256 })
        {
            Array.Clear(pixels);
            for (int y = h-side; y < h; y++)
                for (int x = w-side; x < w; x++) pixels[(y*w+x)*4+1] = 255;
            ColorTrack.Blob? expected = side == 0 ? null : new(w-(side+1)*0.5, h-(side+1)*0.5, side*side);
            Measure($"side={side}", 400, () =>
            {
                double score = ColorTrack.Measure(pixels,w*4,w,h,(0,255,0),0,out var found);
                if (found != expected || score != side*side/(double)(w*h)) throw new Exception("region mismatch");
            }, false);
        }
        Console.WriteLine("CPU_REGIONS_OK");
    }

    private static void Measure(string label, int frames, Action work, bool memory = true)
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
        if (memory) Memory(label);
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
                CheckCrops(dx, 0, 0);
            }
            finally { dx.Release(); }
        }
        Thread.Sleep(300);
        Memory("released");
        Console.WriteLine("RESOURCE_PROBE_OK");
    }
}
