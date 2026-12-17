using DesktopAgent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;

internal sealed partial class FrameProbe
{
    private bool tracking;
    private bool recovery;
    private volatile int baselineX = 160, predictedX = 160;

    private void DrawTracking(Graphics g)
    {
        int x = 160 + (int)Math.Round(110 * Math.Sin(id * 0.035));
        if (id % 250 < 235) g.FillRectangle(Brushes.Lime, x - 4, 24, 9, 9);
        if (recovery && id % 250 is >= 115 and < 130)
            g.FillRectangle(Brushes.Lime, 8, 24, 9, 9);
        g.FillRectangle(Brushes.Orange, baselineX - 4, 40, 9, 9);
        g.FillRectangle(Brushes.Cyan, predictedX - 4, 56, 9, 9);
    }

    // Both feedback loops read the very same image. The reference trajectory
    // and frame number are never used to calculate the next position.
    private void Follow(ShadowCapture path, int[] rect, int limit = 12)
    {
        var track = new ColorTrack(10);
        var target = Marker("#00FF00");
        var orange = Marker("#FFA500");
        var cyan = Marker("#00FFFF");
        var baseline = new List<double>();
        var prediction = new List<double>();
        var timings = new List<double>();
        var copies = new List<double>();
        var compute = new List<double>();
        int last = 0, hidden = 0, invalid = 0, resets = 0;
        bool lost = false;
        var controller = new FollowProgram(3, limit, 1);
        var reference = new FollowProgram(3, limit, 1);
        long initialFallback = path.Fallbacks;
        int ambiguous = 0, confirming = 0, resumed = 0, consecutive = 0;
        bool recovering = false;
        var recoveryTimes = new List<double>();
        long firstClear = 0;
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 6500)
        {
            long start = Stopwatch.GetTimestamp();
            path.Begin(true, true);
            long acquired = Stopwatch.GetTimestamp();
            try
            {
                if (path.ShouldScore(rect))
                {
                    using var frame = new ReflexTick(path.Capture);
                    var bmp = frame.Get(rect, out long at);
                    int current = Decode(bmp);
                    if (current <= 0 || current < last) ++invalid;
                    else if (current != last)
                    {
                        last = current;
                        WatchOps.Score(target, bmp, true, out var position);
                        WatchOps.Score(orange, bmp, true, out var a);
                        WatchOps.Score(cyan, bmp, true, out var b);
                        long observed = path.Owns(rect) ? path.AcquiredAt : at;
                        var estimate = track.Update(position, observed, rect[2], rect[3]);
                        bool duplicate = recovery && current % 250 is >= 115 and < 130;
                        FollowProgram.Output output = default, direct = default;
                        if (recovery)
                        {
                            long now = Stopwatch.GetTimestamp();
                            var input = a == null || b == null ? null : estimate;
                            output = controller.Update(input, observed, now, b?.X ?? 0, input?.FutureY ?? 0);
                            direct = reference.Update(input is { } p ? p with { FutureX = p.X } : null,
                                observed, now, a?.X ?? 0, input?.FutureY ?? 0);
                            if (output.State != direct.State || Math.Abs(output.Dx) > limit + 1e-6 ||
                                Math.Abs(direct.Dx) > limit + 1e-6)
                                throw new Exception("inconsistent controller limits");
                        }
                        if (current % 250 >= 235 || duplicate)
                        {
                            if (estimate != null) throw new Exception("tracking during occlusion");
                            if (recovery && (output.Dx != 0 || output.Dy != 0 || output.State == "following"))
                                throw new Exception("correction during loss");
                            lost = true;
                            consecutive = 0;
                            recovering = true;
                            if (duplicate) ambiguous++; else hidden++;
                        }
                        else if (estimate is { } e && a is { } actualA && b is { } actualB)
                        {
                            if (lost)
                            {
                                if (e.Samples != 1 || e.FutureX != e.X) throw new Exception("stale velocity");
                                resets++;
                                lost = false;
                            }
                            if (recovery)
                            {
                                if (e.Samples == 1) consecutive = 0;
                                if (++consecutive == 1) firstClear = observed;
                                if (consecutive < 3)
                                {
                                    if (output.State != "confirming" || output.Dx != 0 || output.Dy != 0)
                                        throw new Exception("unconfirmed movement");
                                    confirming++;
                                }
                                else if (output.State == "following" && recovering)
                                {
                                    recoveryTimes.Add(Stopwatch.GetElapsedTime(firstClear).TotalMilliseconds);
                                    resumed++;
                                    recovering = false;
                                }
                                if (output.State == "following")
                                {
                                    baselineX = Math.Clamp((int)Math.Round(actualA.X + direct.Dx), 4, 315);
                                    predictedX = Math.Clamp((int)Math.Round(actualB.X + output.Dx), 4, 315);
                                }
                            }
                            else
                            {
                                baselineX = MoveToward(actualA.X, e.X);
                                predictedX = MoveToward(actualB.X, e.FutureX);
                            }
                            if (timer.ElapsedMilliseconds >= 500)
                            {
                                long end = Stopwatch.GetTimestamp();
                                timings.Add(Stopwatch.GetElapsedTime(acquired, end).TotalMilliseconds);
                                copies.Add(Stopwatch.GetElapsedTime(acquired, at).TotalMilliseconds);
                                compute.Add(Stopwatch.GetElapsedTime(at, end).TotalMilliseconds);
                                baseline.Add(Math.Abs(actualA.X - e.X));
                                prediction.Add(Math.Abs(actualB.X - e.X));
                            }
                        }
                        else { ++invalid; consecutive = 0; }
                    }
                }
            }
            finally { path.End(); }
            int delay = path.Delay(4, Stopwatch.GetElapsedTime(start).TotalMilliseconds, true, true);
            if (delay > 0) Thread.Sleep(delay);
        }
        int n = timings.Count;
        if (n == 0) throw new Exception($"no tracking samples: {path.LastError}");
        timings.Sort();
        copies.Sort();
        compute.Sort();
        Console.WriteLine($"Components copy p50/p95={copies[n/2]:F3}/{copies[n*95/100]:F3}ms compute p50/p95={compute[n/2]:F3}/{compute[n*95/100]:F3}ms over5ms={timings.Count(ms => ms > 5)}/{n}");
        baseline.Sort();
        prediction.Sort();
        Console.WriteLine($"Tracking limit={limit} n={n} hidden={hidden} resets={resets} invalid={invalid} gdi={path.Fallbacks-initialFallback} errors={path.Errors} baseline mean/p95={baseline.Average():F2}/{baseline[n*95/100]:F1}px lead10 mean/p95={prediction.Average():F2}/{prediction[n*95/100]:F1}px acquire-control p95={timings[n*95/100]:F3}ms");
        if (path.Errors != 0 || path.Frames == 0 || resets == 0 || invalid > 0)
            throw new Exception("incomplete tracking sequence");
        if (recovery)
        {
            if (hidden == 0 || ambiguous == 0 || resumed < 2 || resumed != resets)
                throw new Exception("missing recovery");
            Console.WriteLine($"Recovery hidden={hidden} ambiguous={ambiguous} confirming={confirming} resumed={resumed} first-clear-to-resume mean/max={recoveryTimes.Average():F2}/{recoveryTimes.Max():F2}ms");
            Console.WriteLine("RECOVERY_OK");
        }

        static WatchOps.Detector Marker(string color) => new() { Kind = "color", Color = color, Tol = 36 };
        static int MoveToward(double from, double to) =>
            Math.Clamp((int)Math.Round(from + Math.Clamp(to - from, -12, 12)), 4, 315);
    }
}
