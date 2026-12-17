using System;
using System.Diagnostics;
using System.Drawing;
using DesktopAgent;

if (args.Length == 1 && args[0] == "--cpu-regions")
{
    ResourceProbe.CpuRegions();
    return;
}

if (args.Length == 1 && args[0] == "--watch-buffers")
{
    WatchBufferTests.Run(true);
    return;
}

if (args.Length == 1 && args[0] == "--resources")
{
    ResourceProbe.Run();
    return;
}

if (args.Length == 2 && args[0] == "--shortcuts")
{
    var examples = System.Text.Json.JsonSerializer.Deserialize<string[][]>(System.IO.File.ReadAllText(args[1]))!;
    var keys = Array.ConvertAll(examples, row => ShortcutSuggestion.Match(row[2]));
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(keys));
    return;
}

if (args.Length is 3 or 4 && args[0] == "--observe-window")
{
    WindowProbe.Run(long.Parse(args[1]), uint.Parse(args[2]),
        args.Length == 4 ? Math.Clamp(double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture), 1, 3600) : 5);
    return;
}

if (args.Length == 1 && args[0] == "--move-dispatch")
{
    MoveDispatchProbe.Run();
    return;
}

if (args.Length == 1 && args[0] == "--input-f24")
{
    InputProbe.Run();
    return;
}

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
}

Check(ReflexTick.Delay(15, 9.2, false) == 15, "legacy delay");
Check(ShortcutSuggestion.Match("次のタブ。") == "ctrl+tab" &&
    ShortcutSuggestion.Match("NEXT TAB") == "ctrl+tab", "offline shortcut suggestion");
Check(ShortcutSuggestion.Match("次のタブに移動してください。") == "ctrl+tab" &&
    ShortcutSuggestion.Match("Please find on this page.") == "ctrl+f" &&
    ShortcutSuggestion.Match("previous tab please") == "ctrl+shift+tab", "polite shortcut requests");
foreach (string invalid in new[] { "undo?", "undo\nnew tab", "元に戻さないで", "undo --compact",
    "find if ready", "undo and close", "select all except photos", "次のタブに移動しないで",
    "please don't undo", "please undo if safe", "次のタブに移動しないでください", "do not undo please" })
    Check(ShortcutSuggestion.Match(invalid) == null, "no partial shortcut match");
Check(ReflexTick.Delay(15, 9.2, true) == 6, "period budget");
Check(ReflexTick.Delay(15, 27, true) == 1, "overrun");
Check(ReflexTick.Delay(15, 0, true) == 15, "fresh start");

int captures = 0;
Bitmap Capture(int x, int y, int w, int h)
{
    captures++;
    return new Bitmap(w, h);
}

for (int i = 1; i <= 2; i++)
{
    using var tick = new ReflexTick(Capture);
    var a = tick.Get([-4, 2, 3, 2], out long firstCapture);
    Check(ReferenceEquals(a, tick.Get([-4, 2, 3, 2], out long cachedCapture)), "identical absolute rectangle");
    Check(firstCapture == cachedCapture && firstCapture > 0, "preserve timestamp on cache hit");
    Check(!ReferenceEquals(a, tick.Get([-3, 2, 3, 2])), "overlap is not identity");
    Check(!ReferenceEquals(a, tick.Get([-4, 2, 3, 1])), "size matters");
    Check(captures == 3 * i, "new tick must recapture");
}

var shadow = new WatchOps.Watch { Shadow = true };
Check(!WatchOps.UseDxgi(false, [shadow]), "opt in only");
Check(!WatchOps.UseDxgi(true, []), "idle");
Check(!WatchOps.UseDxgi(true, [shadow, new()]), "mixed watch must use GDI");
Check(WatchOps.UseDxgi(true, [shadow]), "shadow only");
var edge = new WatchOps.Watch { Shadow = true, Edge = true };
Check(WatchOps.UseEvents(true, 4, [edge]), "event mode");
Check(!WatchOps.UseEvents(false, 4, [edge]), "events opt in");
Check(!WatchOps.UseEvents(true, 5, [edge]), "respect slower periods");
Check(!WatchOps.UseEvents(true, 4, [edge, shadow]), "level watches keep cadence");
Check(!WatchOps.UseEvents(true, 4, [edge, new() { Edge = true }]), "no acting events");
var fake = new FakeFrame();
int opens = 0;
long currentMs = 0;
using (var backend = new ShadowCapture(() => { ++opens; return fake; }, Capture, () => currentMs))
{
    captures = 0;
    backend.Begin(true, true);
    Check(backend.AcquiredAt > 0 && backend.Owns([0,0,2,2]) && !backend.Owns([-1,0,2,2]), "capture time source");
    Check(fake.WaitMs == 8 && backend.Delay(4, 2, true, true) == 0, "update-paced");
    Check(backend.Delay(4, 0.1, true, true) == 1, "yield on burst");
    Check(backend.Delay(4, 2, true, false) == 2, "regular periodic");
    using (var shared = new ReflexTick(backend.Capture))
    {
        shared.Get([0,0,2,2]);
        shared.Get([0,0,2,2]);
        shared.Get([1,0,2,2]);
        Check(fake.Copies == 2 && backend.Frames == 1 && captures == 0, "one texture two crops");
    }
    backend.End();
    fake.Ready = false;
    Check(backend.AcquiredAt == 0 && !backend.Owns([0,0,2,2]), "clear capture timestamp");
    backend.Begin();
    Check(!backend.ShouldScore([0,0,2,2]), "skip unchanged edge");
    Check(backend.ShouldScore([-1,0,2,2]), "secondary output still scored");
    backend.End();
    backend.Begin(false);
    Check(fake.WaitMs == 1, "normal acquisition");
    Check(backend.ShouldScore([0,0,2,2]), "level refire");
    using (backend.Capture(0,0,2,2)) Check(captures == 1, "no stale bitmap on timeout");
    backend.End();
    Check(fake.Releases == 3, "release including cursor-only");
    currentMs = 100;
    backend.Begin();
    Check(backend.ShouldScore([0,0,2,2]), "periodic refresh");
    backend.End();
    fake.Ready = true;
    fake.Lost = true;
    backend.Begin();
    using (backend.Capture(0,0,2,2)) Check(fake.Closed && captures == 2, "lost device");
    Check(backend.Delay(4, 0.1, true, true) == 4, "pace fallback");
    backend.End();
    backend.Begin();
    using (backend.Capture(0,0,2,2)) Check(opens == 1 && captures == 3, "device retry backoff");
    backend.End();
}
using (var missing = new ShadowCapture(() => throw new DllNotFoundException(), Capture))
{
    missing.Begin();
    using (missing.Capture(0,0,2,2)) Check(missing.Errors == 1 && missing.Fallbacks == 1, "missing DLL");
    missing.End();
}

using var image = new Bitmap(3, 2);
using (var g = Graphics.FromImage(image)) g.Clear(Color.Black);
image.SetPixel(1, 0, Color.White);
image.SetPixel(2, 1, Color.White);
var color = new WatchOps.Detector { Kind = "color", Color = "#FFFFFF", Tol = 0 };
var template = new WatchOps.Detector
{
    TplCache = [0, 255, 0, 0, 0, 255], TplW = 3, TplH = 2
};
for (int i = 0; i < 32; i++)
{
    Check(WatchOps.Score(color, image) == 2.0 / 6, "color fraction");
    template.KeyColor = i % 2 == 0 ? null : "#FFFFFF";
    Check(Math.Abs(WatchOps.Score(template, image) - 1) < 1e-6, "gray/keyed template");
}
template.LookCache = template.TplCache;
template.LookW = 3;
template.LookH = 2;
Check(WatchOps.Score(template, image) == 0, "lookalike subtraction");

using var sample = new Bitmap(520, 170);
for (int i = 0; i < 20; i++) WatchOps.Score(color, sample);
var times = new double[200];
long startBytes = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < times.Length; i++)
{
    long start = Stopwatch.GetTimestamp();
    WatchOps.Score(color, sample);
    times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
long bytes = (GC.GetAllocatedBytesForCurrentThread() - startBytes) / times.Length;
Array.Sort(times);
Console.WriteLine($"Color score only (520x170): p50={times[99]:F3} ms p95={times[189]:F3} ms p99={times[197]:F3} ms managed={bytes} B/op");
Check(bytes < 520 * 170 * 4, "unexpected full pixel array allocation per score");
if (Array.IndexOf(args, "--live") >= 0)
{
    // Same timer resolution as serve. No images saved, watches armed or inputs sent.
    bool raised = NativeMethods.timeBeginPeriod(1) == 0;
    try
    {
        foreach (int interval in new[] { 0, 10, 8, 4 })
        {
            var capture = new double[300];
            var periods = new double[capture.Length];
            long previous = Stopwatch.GetTimestamp();
            for (int i = -20; i < periods.Length; ++i)
            {
                long start = Stopwatch.GetTimestamp();
                using (var bmp = DesktopOps.CaptureBitmap(0, 0, 520, 170))
                {
                    if (i >= 0) capture[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    WatchOps.Score(color, bmp);
                }
                if (i >= 0) periods[i] = Stopwatch.GetElapsedTime(previous, start).TotalMilliseconds;
                previous = start;
                if (interval > 0)
                    System.Threading.Thread.Sleep(ReflexTick.Delay(interval, Stopwatch.GetElapsedTime(start).TotalMilliseconds, true));
            }
            Array.Sort(capture);
            Array.Sort(periods);
            double hz = periods.Length * 1000 / System.Linq.Enumerable.Sum(periods);
            Console.WriteLine($"GDI+score interval={interval}ms loop={hz:F1}Hz period p50/p95={periods[149]:F3}/{periods[284]:F3}ms capture p50/p95={capture[149]:F3}/{capture[284]:F3}ms");
        }
    }
    finally { if (raised) NativeMethods.timeEndPeriod(1); }
}
if (Array.IndexOf(args, "--dxgi") >= 0)
{
    using var dx = new DxgiCapture();
    var copy = new System.Collections.Generic.List<double>();
    var scored = new System.Collections.Generic.List<double>();
    int missed = 0;
    var clock = Stopwatch.StartNew();
    while (clock.Elapsed.TotalSeconds < 5)
    {
        try
        {
            if (!dx.Acquire(25)) { missed++; continue; }
            long start = Stopwatch.GetTimestamp();
            using var bmp = dx.Copy(0, 0, 520, 170);
            copy.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            WatchOps.Score(color, bmp);
            scored.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (copy.Count == 1)
            {
                using var other = dx.Copy(3, 4, 17, 13);
                for (int y = 0; y < other.Height; ++y)
                for (int x = 0; x < other.Width; ++x)
                    Check(bmp.GetPixel(x+3,y+4).ToArgb() == other.GetPixel(x,y).ToArgb(), "shared texture ROI");
                try { using var invalid = dx.Copy(-1, 0, 2, 2); Check(false, "outside output"); }
                catch (ArgumentException) { }
            }
        }
        finally { dx.Release(); }
    }
    clock.Stop();
    dx.Dispose();
    Check(copy.Count > 0, "no desktop updates");
    copy.Sort();
    scored.Sort();
    int n = copy.Count;
    Console.WriteLine($"DXGI frames={n} noImage={missed} updates={n/clock.Elapsed.TotalSeconds:F1}Hz copy p50/p95={copy[n/2]:F3}/{copy[n*95/100]:F3}ms copy+score p50/p95/p99={scored[n/2]:F3}/{scored[n*95/100]:F3}/{scored[n*99/100]:F3}ms");

    using var path = new ShadowCapture(() => new DxgiCapture(), DesktopOps.CaptureBitmap);
    bool raised = NativeMethods.timeBeginPeriod(1) == 0;
    try
    {
        int ticks = 0;
        clock.Restart();
        while (clock.Elapsed.TotalSeconds < 5)
        {
            long start = Stopwatch.GetTimestamp();
            path.Begin();
            try
            {
                using var frame = new ReflexTick(path.Capture);
                int[] rect = [0,0,520,170];
                if (path.ShouldScore(rect)) WatchOps.Score(color, frame.Get(rect));
                ++ticks;
            }
            finally { path.End(); }
            System.Threading.Thread.Sleep(ReflexTick.Delay(4, Stopwatch.GetElapsedTime(start).TotalMilliseconds, true));
        }
        clock.Stop();
        Console.WriteLine($"Shadow interval=4ms ticks={ticks} loop={ticks/clock.Elapsed.TotalSeconds:F1}Hz scored={(ticks-path.Skipped)/clock.Elapsed.TotalSeconds:F1}Hz frames={path.Frames} fallback={path.Fallbacks} skipped={path.Skipped} errors={path.Errors}");
        Check(path.Errors == 0 && path.Frames > 0 && path.Frames + path.Fallbacks + path.Skipped == ticks, "shadow capture path");
    }
    finally { if (raised) NativeMethods.timeEndPeriod(1); }
}
using (var marker = new Bitmap(128, 16))
{
    using var g = Graphics.FromImage(marker);
    foreach (int id in new[] { 0, 1, 2, 255, 256, 1023, 65535 })
    {
        FrameProbe.Draw(g, id);
        Check(FrameProbe.Decode(marker) == id, "frame marker round trip");
    }
    g.Clear(Color.Black);
    Check(FrameProbe.Decode(marker) == -1, "obscured marker");
}
PlanTests.Run();
WatchBufferTests.Run(false);
{
    var pace = new ShadowPacing();
    for (int i = 0; i < 3; i++) Check(pace.Update(4, 10, true) == 0, "ignore short spikes");
    Check(pace.Update(4, 10, true) == 2, "sustained pressure");
    for (int i = 0; i < 100; i++) pace.Update(4, 50, true);
    Check(pace.ExtraMs == 8, "bounded backoff");
    for (int i = 0; i < 16; i++) pace.Update(4, 1, true);
    Check(pace.ExtraMs == 7, "gradual recovery");
    Check(pace.Update(4, 10, false) == 0, "acting watch resets backoff");
}
{
    using var tplBmp = new Bitmap(8, 8);
    using (var g = Graphics.FromImage(tplBmp))
    {
        g.Clear(Color.Lime);
        g.FillRectangle(Brushes.Red, 0, 0, 4, 5);
    }
    using var scaled = new Bitmap(tplBmp, 12, 12);
    using var region = new Bitmap(36, 24);
    // A screen capture is opaque: record the resized pixels as solid colors instead of
    // alpha-blending their semi-transparent resampling edges onto the background.
    using (var g = Graphics.FromImage(region)) g.Clear(Color.Black);
    for (int y = 0; y < scaled.Height; y++)
        for (int x = 0; x < scaled.Width; x++)
        {
            var c = scaled.GetPixel(x, y);
            region.SetPixel(8 + x, 4 + y, Color.FromArgb(255, c.R, c.G, c.B));
        }
    var hit = DesktopOps.MatchRegion(tplBmp, region, -100, 30, 0.99, [1, 1.5, 2]);
    Check(hit is { X: -92, Y: 34, W: 12, H: 12 }, "single frame scale search and virtual origin");
    Check(DesktopOps.MatchRegion(tplBmp, region, 0, 0, 0.99, null) == null, "original size only by default");
    Check(DesktopOps.MatchRegion(tplBmp, region, 0, 0, 0.99, [4]) == null, "skip oversized templates");
    bool invalid = false;
    try { DesktopOps.MatchRegion(tplBmp, region, 0, 0, 0.99, [1, double.NaN]); }
    catch (AgentError) { invalid = true; }
    Check(invalid, "validate all scales");
}
TrackTests.Run();
FollowTests.Run();
FollowInputTests.Run();
ReviewFixTests.Run();
LatencyModeTests.Run();
ReadbackTests.Run();
AutoColorTests.Run();
FrameProbe.CheckObjectLifetime();
FrameProbe.EarlyLead = Array.IndexOf(args, "--early-lead") >= 0;
FrameProbe.Prefetch = Array.IndexOf(args, "--prefetch") >= 0;
FrameProbe.TwoConfirm = FrameProbe.EarlyLead || Array.IndexOf(args, "--two-confirm") >= 0;
if (Array.IndexOf(args, "--association") >= 0) FrameProbe.MeasureAssociation();
FrameProbe.MeasureObjects(null);
if (Array.IndexOf(args, "--multi") >= 0) FrameProbe.Run(multi: true);
if (Array.IndexOf(args, "--rate") is int rateArg and >= 0)
{
    if (rateArg + 1 < args.Length && double.TryParse(args[rateArg + 1], System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out double rateSeconds)) FrameProbe.RateSeconds = Math.Clamp(rateSeconds, 1, 600);
    FrameProbe.Run(rate: true);
}
if (Array.IndexOf(args, "--multi-60") >= 0) FrameProbe.Run(multi: true, paced: true);
if (Array.IndexOf(args, "--gpu-color") >= 0) FrameProbe.Run(tracking: true, gpuColor: true);
if (Array.IndexOf(args, "--gpu-track") >= 0) FrameProbe.Run(tracking: true, recovery: true, gpuTrack: true);
if (Array.IndexOf(args, "--pipeline") >= 0) FrameProbe.Run(pipeline: true);
if (Array.IndexOf(args, "--probe") >= 0) FrameProbe.Run();
if (Array.IndexOf(args, "--dispatch") >= 0) FrameProbe.Run(dispatch: true);
if (Array.IndexOf(args, "--track") >= 0) FrameProbe.Run(tracking: true);
if (Array.IndexOf(args, "--recover") >= 0) FrameProbe.Run(tracking: true, recovery: true);
Console.WriteLine("REFLEX_TICK_OK");

sealed class FakeFrame : IDesktopFrame
{
    public Rectangle Bounds => new(0,0,520,170);
    public bool Ready = true, Lost, Closed;
    public int Copies, Releases;
    public uint WaitMs;
    public bool Acquire(uint waitMs) { WaitMs = waitMs; return Ready; }
    public Bitmap Copy(int x, int y, int width, int height)
    {
        if (Lost) throw new InvalidOperationException();
        ++Copies;
        return new Bitmap(width, height);
    }
    public void Release() => ++Releases;
    public void Dispose() => Closed = true;
}
