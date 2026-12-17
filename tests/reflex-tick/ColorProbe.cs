using DesktopAgent;
using System;
using System.Diagnostics;
using System.Drawing;

internal sealed partial class FrameProbe
{
    private static void MeasureColor(Point origin)
    {
        using var dx = new DxgiCapture();
        var detector = new WatchOps.Detector { Kind = "color" };
        int regions = 0;
        foreach (var (w, h) in new[] { (127, 71), (520, 170), (960, 540), (1280, 720), (1920, 1080) })
        {
            if (!dx.Bounds.Contains(new Rectangle(origin.X, origin.Y, w, h))) continue;
            ++regions;
            int[] r = [origin.X, origin.Y, w, h];
            var cpu = new double[100];
            var gpu = new double[100];
            int samples = 0, partial = 0;
            var timeout = Stopwatch.StartNew();
            while (samples < 220 && timeout.Elapsed.TotalSeconds < 12)
            {
                try
                {
                    if (!dx.Acquire(25)) continue;
                    (detector.Color, detector.Tol) = ((samples / 2) % 6) switch
                    {
                        0 => ("#FFA500", 0),
                        1 => ("#FFA001", 5),
                        2 => ("#FFA001", 4),
                        3 => ("#00FFFF", 22),
                        4 => ("#282828", 0),
                        _ => ("#7F125A", 255)
                    };
                    bool gpuFirst = samples % 2 == 0;
                    long start = Stopwatch.GetTimestamp();
                    double first = gpuFirst ? Gpu() : Cpu();
                    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    double second = gpuFirst ? Cpu() : Gpu();
                    if (first != second || (detector.Tol == 255 && first != 1))
                        throw new Exception($"color mismatch {w}x{h} {detector.Color} tol={detector.Tol} {first} vs {second}");
                    if (first > 0 && first < 1) partial++;
                    if (samples >= 20) (gpuFirst ? gpu : cpu)[(samples - 20) / 2] = ms;
                    ++samples;
                }
                finally { dx.Release(); }
            }
            if (samples < 220 || partial == 0) throw new Exception("insufficient color samples");
            Array.Sort(cpu);
            Array.Sort(gpu);
            Console.WriteLine($"{w}x{h} matched={samples} partial={partial} CPU p50/p95={cpu[49]:F3}/{cpu[94]:F3}ms GPU p50/p95={gpu[49]:F3}/{gpu[94]:F3}ms");

            double Gpu() => dx.ColorScore(r, detector.Color!, detector.Tol);
            double Cpu()
            {
                using var crop = dx.Copy(r[0], r[1], w, h);
                return WatchOps.Score(detector, crop);
            }
        }
        if (regions < 2) throw new Exception("display too small");
        int[] region = [origin.X, origin.Y, Math.Min(1280, dx.Bounds.Width-origin.X),
            Math.Min(720, dx.Bounds.Height-origin.Y)];
        var policy = new AutoColor();
        detector.Color = "#00FF00";
        detector.Tol = 12;
        detector.Threshold = 40.0 / (region[2] * region[3]);
        bool over = false;
        int checkedFrames = 0, edges = 0;
        var clock = Stopwatch.StartNew();
        var elapsed = new double[360];
        while (checkedFrames < elapsed.Length && clock.Elapsed.TotalSeconds < 15)
        {
            try
            {
                if (!dx.Acquire(25)) continue;
                using var frame = new ReflexTick(dx.Copy);
                long start = Stopwatch.GetTimestamp();
                double actual = policy.Score(dx, detector, region, frame, over, out var review);
                elapsed[checkedFrames++] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                // Deliberately read every crop outside the timer for independent validation.
                if (actual != WatchOps.Score(detector, frame.Get(region))) throw new Exception("auto score mismatch");
                if (!over && actual >= detector.Threshold)
                {
                    if (review == null) throw new Exception("missing review crop");
                    edges++;
                }
                over = actual >= detector.Threshold;
            }
            finally { dx.Release(); }
        }
        if (checkedFrames != elapsed.Length || policy.Status()["error"] != null || policy.GpuScores == 0)
            throw new Exception($"incomplete auto test {policy.Status()}");
        Array.Sort(elapsed);
        Console.WriteLine($"Auto {region[2]}x{region[3]} matched={checkedFrames} edges={edges} p50/p95={elapsed[179]:F3}/{elapsed[341]:F3}ms {policy.Status().ToJsonString()}");
        Console.WriteLine("GPU_COLOR_OK");
    }
}
