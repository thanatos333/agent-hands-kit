using DesktopAgent;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Text.Json.Nodes;

internal sealed partial class FrameProbe
{
    private static void MeasureTracking(Point origin)
    {
        using var dx = new DxgiCapture();
        var detector = new WatchOps.Detector { Kind = "color", Color = "#00FF00", Tol = 0 };
        int regions = 0;
        foreach (var (w, h) in new[] { (320,72), (520,170), (1280,720), (1920,1080) })
        {
            if (!dx.Bounds.Contains(new Rectangle(origin.X, origin.Y, w, h))) continue;
            ++regions;
            int[] r = [origin.X, origin.Y, w, h];
            var cpu = new double[150];
            var gpu = new double[150];
            int samples = 0, visible = 0, ambiguous = 0, absent = 0;
            var timeout = Stopwatch.StartNew();
            while (samples < 320 && timeout.Elapsed.TotalSeconds < 15)
            {
                try
                {
                    if (!dx.Acquire(25)) continue;
                    if (samples == 0)
                    {
                        // The two halves of a Gray-code cell have opposite
                        // brightness. Same dimensions, different screen origin.
                        int x = r[0] + Cell/2, y = r[1] + Cell/2;
                        dx.Prefetch([x,y,1,1]);
                        using var bottom = dx.Copy(x,y+Cell,1,1);
                        using var top = dx.Copy(x,y,1,1);
                        if (Math.Abs(top.GetPixel(0,0).R - bottom.GetPixel(0,0).R) < 60)
                            throw new Exception("staged region reused for another origin");
                        if (dx.TrackScore([r[0], r[1], 64, 64], "#123456", 255, out var full) != 1 ||
                            full != new ColorTrack.Blob(31.5,31.5,4096) ||
                            dx.TrackScore([r[0], r[1], 65, 64], "#123456", 255, out var overflow) != null ||
                            overflow != null) throw new Exception("point limit");
                    }
                    bool gpuFirst = samples % 2 == 0;
                    long start = Stopwatch.GetTimestamp();
                    var first = gpuFirst ? Gpu() : Cpu();
                    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var second = gpuFirst ? Cpu() : Gpu();
                    if (first != second) throw new Exception($"track mismatch {w}x{h}: {first} vs {second}");
                    if (first.Item2.HasValue) visible++;
                    else if (first.Item1 == 0) absent++;
                    else ambiguous++;
                    if (samples >= 20) (gpuFirst ? gpu : cpu)[(samples - 20)/2] = ms;
                    ++samples;
                }
                finally { dx.Release(); }
            }
            if (samples < 320 || visible == 0 || (w == 320 && (absent == 0 || ambiguous == 0)))
                throw new Exception($"insufficient samples {samples}/{visible}/{absent}/{ambiguous}");
            Array.Sort(cpu);
            Array.Sort(gpu);
            Console.WriteLine($"{w}x{h} matched={samples} located={visible} absent={absent} unresolved={ambiguous} CPU p50/p95={cpu[74]:F3}/{cpu[142]:F3}ms GPU p50/p95={gpu[74]:F3}/{gpu[142]:F3}ms");

            (double, ColorTrack.Blob?) Gpu()
            {
                double? score = dx.TrackScore(r, detector.Color!, detector.Tol, out var point);
                return (score ?? throw new Exception("dense background exceeds point limit"), point);
            }
            (double, ColorTrack.Blob?) Cpu()
            {
                using var crop = dx.Copy(r[0], r[1], w, h);
                return (WatchOps.Score(detector, crop, true, out var point), point);
            }
        }
        if (regions < 2) throw new Exception("display too small");
        CheckAutoFollow(dx, origin, detector, false);
        CheckAutoFollow(dx, origin, detector, true);
        // An abandoned dense result must not contaminate the next sparse one.
        int expired = 0, fresh = 0;
        bool challenge = true;
        int[] small = [origin.X, origin.Y, 64, 64];
        var clock = Stopwatch.StartNew();
        while (fresh < 20 && clock.Elapsed.TotalSeconds < 5)
        {
            try
            {
                if (!dx.Acquire(25)) continue;
                long now = Stopwatch.GetTimestamp();
                if (challenge && !dx.TryTrack(small, "#FFFFFF", 255, now + Stopwatch.Frequency / 20000,
                    out _, out _, null)) expired++;
                challenge = false;
                if (!dx.TryTrack(small, "#00FF00", 0, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 100,
                    out var score, out var found, null)) continue;
                using var image = dx.Copy(small[0], small[1], small[2], small[3]);
                if (score != WatchOps.Score(detector, image, true, out var expected) || found != expected)
                    throw new Exception("stale result after deadline");
                fresh++;
                challenge = true;
            }
            finally { dx.Release(); }
        }
        if (fresh < 20) throw new Exception("unable to recover after short deadline");
        Console.WriteLine($"Bounded stress 50us rejected={expired} recovered={fresh}");
        Console.WriteLine("GPU_TRACK_OK");
    }

    private static void CheckAutoFollow(DxgiCapture dx, Point origin, WatchOps.Detector detector, bool bounded)
    {
        int[] rect = [origin.X, origin.Y, Math.Min(1280, dx.Bounds.Width-origin.X),
            Math.Min(720, dx.Bounds.Height-origin.Y)];
        detector.Threshold = 40.0 / (rect[2] * rect[3]);
        var policy = new AutoColor();
        var watch = new WatchOps.Watch { Id = "follow", Det = "marker", Shadow = true,
            Edge = true, Track = new ColorTrack(10), ColorRoute = policy };
        watch.ConfigureFollow(new JsonObject { ["maxDecisionMs"] = 5, ["boundedGpu"] = bounded });
        int stopped = 0, samples = 0, edges = 0, skipped = 0;
        var times = new double[400];
        var timer = Stopwatch.StartNew();
        while (samples < times.Length && timer.Elapsed.TotalSeconds < 15)
        {
            try
            {
                if (!dx.Acquire(25)) continue;
                long at = Stopwatch.GetTimestamp();
                using var frame = new ReflexTick(dx.Copy);
                if (bounded && samples == 0 && skipped == 0 &&
                    dx.TryTrack(rect, detector.Color!, detector.Tol, at - 1, out _, out _, null))
                    throw new Exception("expired GPU request accepted");
                var result = policy.ScoreUntil(dx, detector, rect, frame, watch.WasOver, true,
                    out var review, out var point, null, watch.Follow!.GpuDeadline(at));
                if (result is not double score)
                {
                    watch.Observe(null);
                    if (point != null || review != null || watch.Follow.Snapshot()["state"]!.GetValue<string>() == "following")
                        throw new Exception("stale output on GPU timeout");
                    skipped++;
                    continue;
                }
                bool over = score >= detector.Threshold;
                watch.Observe(over ? point : null, at, rect[2], rect[3]);
                times[samples++] = Stopwatch.GetElapsedTime(at).TotalMilliseconds;
                if (!watch.WasOver && over)
                {
                    if (review == null) throw new Exception("missing review crop");
                    edges++;
                }
                watch.WasOver = over;
                // CPU oracle runs outside the measured decision on the same acquired frame.
                double reference = WatchOps.Score(detector, frame.Get(rect), true, out var expected);
                if (score != reference || point != expected) throw new Exception("automatic tracker mismatch");
                if (!over || expected == null)
                {
                    var state = watch.Follow!.Snapshot();
                    if (state["dx"]!.GetValue<double>() != 0 || state["dy"]!.GetValue<double>() != 0 ||
                        state["state"]!.GetValue<string>() == "following") throw new Exception("motion after loss");
                    stopped++;
                }
            }
            finally { dx.Release(); }
        }
        var recovered = watch.Follow!.Snapshot()["recoveries"]!.GetValue<int>();
        if (samples != times.Length || policy.GpuScores == 0 || policy.Status()["error"] != null ||
            stopped == 0 || recovered == 0 || watch.Acts)
            throw new Exception($"incomplete auto follow: bounded={bounded} samples={samples} stopped={stopped} recovered={recovered} {policy.Status().ToJsonString()}");
        Array.Sort(times);
        Console.WriteLine($"Bounded={bounded} skipped={skipped} late={watch.Follow.Snapshot()["lateObservations"]}");
        Console.WriteLine($"Auto follow {rect[2]}x{rect[3]} matched={samples} stopped={stopped} recovered={recovered} edges={edges} p50/p95={times[199]:F3}/{times[379]:F3}ms over5ms={Array.FindAll(times, ms => ms > 5).Length} {policy.Status().ToJsonString()}");
    }
}
