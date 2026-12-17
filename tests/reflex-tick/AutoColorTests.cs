using DesktopAgent;
using System;
using System.Diagnostics;
using System.Drawing;

internal sealed class AutoColorTests : IDeadlineTracker
{
    private int _prefetches;
    public void Prefetch(int[] rect) => _prefetches++;
    public bool TryTrack(int[] r, string color, int tolerance, long deadline, out double? score,
        out ColorTrack.Blob? blob, BlobSet? objects)
    {
        blob = new ColorTrack.Blob(1.5,1.5,16);
        objects?.Add(blob.Value);
        score = 1;
        return deadline > 1;
    }
    public double? TrackScore(int[] r, string color, int tolerance, out ColorTrack.Blob? blob, BlobSet? objects = null)
    {
        blob = objects == null ? new(0, 0, 4) : new(1.5, 1.5, 16);
        objects?.Add(blob.Value);
        objects?.Add(new(0, 0, 4));
        return _unavailable ? null : _score;
    }
    private double _score;
    private bool _unavailable;
    public double ColorScore(int[] r, string color, int tolerance) =>
        _unavailable ? throw new EntryPointNotFoundException() : _score;

    internal static void Run()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }
        static AutoColor Sample(long gpuTime)
        {
            var policy = new AutoColor();
            for (int i = 0; i < 18; ++i)
            {
                Check(policy.UseGpu == (i % 2 == 1), "unbalanced sampling");
                policy.Record(policy.UseGpu ? gpuTime : 1000);
            }
            return policy;
        }
        Check(!Sample(950).UseGpu && !Sample(1500).UseGpu, "prefer CPU for small or negative gain");
        var unreliable = new AutoColor();
        for (int i = 0; i < 18; ++i) unreliable.Record(unreliable.UseGpu ? 100 : 1000, i == 1 || i == 15);
        Check(!unreliable.UseGpu, "timeouts veto a fast GPU median");
        var intermittent = Sample(100);
        intermittent.Record(100, true);
        intermittent.Record(100);
        Check(intermittent.UseGpu, "single miss does not force fallback");
        intermittent.Record(100, true);
        Check(!intermittent.UseGpu, "two misses switch to CPU");
        for (int i = 0; i < 30; ++i)
        {
            Check(!intermittent.UseGpu, "CPU recovery window");
            intermittent.Record(1000);
        }
        intermittent.Record(1000);
        Check(intermittent.UseGpu, "retry GPU sampling after recovery");
        var fast = Sample(500);
        Check(fast.UseGpu, "select faster GPU");
        for (int i = 0; i < 3; i++) fast.Record(Stopwatch.Frequency / 100);
        Check(!fast.UseGpu, "reprobe after latency spike");
        fast = Sample(500);
        for (int i = 0; i < 300; ++i) fast.Record(1);
        Check(!fast.UseGpu, "periodic reprobe");

        var d = new WatchOps.Detector { Kind = "color", Color = "#FFFFFF", Tol = 0, Threshold = 0.5 };
        int copies = 0;
        var gpu = new AutoColorTests();
        double Score(AutoColor policy, bool over, bool expectCrop)
        {
            using var frame = new ReflexTick((x, y, w, h) =>
            {
                ++copies;
                var b = new Bitmap(w,h);
                using var g = Graphics.FromImage(b);
                g.Clear(gpu._score == 1 ? Color.White : Color.Black);
                return b;
            });
            double value = policy.Score(gpu, d, [0,0,4,4], frame, over, out var crop);
            Check((crop != null) == expectCrop, "review crop ownership");
            return value;
        }
        var route = new AutoColor();
        Check(Score(route, false, true) == 0, "CPU sample");
        Check(Score(route, false, true) == 0 && route.Checks == 1, "first GPU result verified");
        route = Sample(200);
        Check(Score(route, false, false) == 0 && copies == 2, "negative avoids readback");
        Check(gpu._prefetches == 1, "only mandatory GPU verification queues a copy");
        gpu._score = 1;
        Check(Score(route, false, true) == 1 && copies == 3, "edge keeps crop");
        Check(Score(route, true, false) == 1 && copies == 3, "steady over avoids readback");
        gpu._score = 0.75;
        Check(Score(route, false, true) == 0 && !route.UseGpu, "mismatch rejects false positive");
        gpu._unavailable = true;
        route = Sample(200);
        Check(Score(route, false, true) == 0 && !route.UseGpu, "older DLL fallback");
        using var white = new ReflexTick((x,y,w,h) =>
        {
            var b = new Bitmap(w,h);
            using var g = Graphics.FromImage(b);
            g.Clear(Color.White);
            return b;
        });
        route = Sample(200);
        var score = route.Score(gpu, d, [0,0,4,4], white, true, true, out _, out var point);
        Check(score == 1 && route.Overflows == 1 && point == new ColorTrack.Blob(1.5,1.5,16), "overflow recomputes complete blob");
        gpu._unavailable = false;
        gpu._score = 1;
        var cached = new AutoColor();
        cached.Record(100);
        cached.Score(gpu, d, [0,0,4,4], white, true, out _);
        Check(cached.Checks == 1 && gpu._prefetches == 1, "reuse cached verification crop");
        route.Score(gpu, d, [0,0,4,4], white, false, true, out _, out point);
        Check(!route.UseGpu && point == new ColorTrack.Blob(1.5,1.5,16), "equal score wrong centroid");
        route = Sample(200);
        var extra = new BlobSet();
        route.Score(gpu, d, [0,0,4,4], white, false, true, out _, out _, extra);
        Check(!route.UseGpu && extra.Count == 1 && extra[0].Area == 16, "reject spurious secondary object");
        route = new AutoColor();
        gpu._unavailable = true;
        for (int i = 0; i < 3; i++)
            route.Score(gpu, d, [0,0,4,4], white, true, true, out _, out _, extra);
        gpu._unavailable = false;
        route.Score(gpu, d, [0,0,4,4], white, true, true, out _, out _, extra);
        Check(route.Overflows == 1 && route.Checks == 1 && extra.Count == 1 && !route.UseGpu,
            "first usable GPU sample after overflow still requires verification");
        route = Sample(200);
        var stale = route.ScoreUntil(gpu, d, [0,0,4,4], white, true, true, out var crop, out point, extra, 1);
        Check(stale == null && crop == null && point == null && extra.Count == 0 && route.CpuScores == 0,
            "timeout must discard output without synchronous CPU copy");
        var fresh = route.ScoreUntil(gpu, d, [0,0,4,4], white, true, true, out crop, out point, extra, 2);
        Check(fresh == 1 && crop != null && route.Checks == 1 && extra.Count == 1 && route.UseGpu,
            "first usable result after timeout must be verified");
        route = new AutoColor();
        route.Record(100);
        int queued = gpu._prefetches;
        using var empty = new ReflexTick((_,_,_,_) => throw new Exception("unexpected copy"));
        var expired = route.ScoreUntil(gpu, d, [0,0,4,4], empty, true, true, out _, out _, extra, 1);
        Check(expired == null && gpu._prefetches == queued, "expired mandatory check skips prefetch");
        Console.WriteLine("AUTO_COLOR_OK");
    }
}
