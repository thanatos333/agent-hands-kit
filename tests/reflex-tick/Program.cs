using System;
using System.Diagnostics;
using System.Drawing;
using DesktopAgent;

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
}

Check(ReflexTick.Delay(15, 9.2, false) == 15, "legacy delay");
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
    var a = tick.Get([-4, 2, 3, 2]);
    Check(ReferenceEquals(a, tick.Get([-4, 2, 3, 2])), "identical absolute rectangle");
    Check(!ReferenceEquals(a, tick.Get([-3, 2, 3, 2])), "overlap is not identity");
    Check(!ReferenceEquals(a, tick.Get([-4, 2, 3, 1])), "size matters");
    Check(captures == 3 * i, "new tick must recapture");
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
Console.WriteLine("REFLEX_TICK_OK");
