using DesktopAgent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;

internal sealed partial class FrameProbe
{
    private bool multi;
    private bool paced;
    internal static bool TwoConfirm;
    internal static bool EarlyLead;
    internal static bool Prefetch;

    internal static void MeasureAssociation()
    {
        foreach (int count in new[] { 3, 8 })
        {
            var blobs = new BlobSet();
            for (int i = 0; i < count; i++) blobs.Add(new(12 + 32*i, 12, 25));
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            var group = new MultiTrack(count, 10);
            long step = Stopwatch.Frequency / 200;
            group.Update(blobs, step, 320, 72);
            long setup = GC.GetAllocatedBytesForCurrentThread() - bytes;
            for (int i = 2; i <= 1000; i++) group.Update(blobs, i*step, 320, 72);
            bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 1001; i <= 11000; i++) group.Update(blobs, i*step, 320, 72);
            double us = Stopwatch.GetElapsedTime(start).TotalMicroseconds / 10000;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (group.Snapshot(11000*step).Count != count || allocated != 0)
                throw new Exception($"association count or allocation regression: {allocated}");
            Console.WriteLine($"Association n={count} setup={setup}B update={us:F3}us allocated={allocated}B");
        }
    }
    // Publish the three outputs as a unit so a repaint cannot mix generations.
    private sealed record Command(int Source, long Issued, int Adaptive, int Fixed, int Direct);
    private volatile Command command = new(0, 0, 160, 160, 160);
    private readonly Command?[] painted = new Command?[256];
    private static int LeftPath(int frame) => 20 + 4 * Math.Abs((frame % 140) - 70);

    // At 60 Hz a five-frame gap plus the next observation can exceed the
    // 100 ms ID lifetime. Use a shorter disappearance for the third marker.
    private static bool ThirdVisible(int frame, bool paced) => frame % 100 >= (paced ? 2 : 5);
    private static void DrawObjects(Graphics g, int frame, bool paced = false)
    {
        int x = LeftPath(frame);
        g.FillRectangle(Brushes.Lime, x - 4, 24, 9, 9);
        g.FillRectangle(Brushes.Lime, 320 - x - 4, 24, 9, 9);
        if (ThirdVisible(frame, paced)) g.FillRectangle(Brushes.Lime, 150, 46, 9, 9);
    }

    internal static void MeasureObjects(Point? origin, FrameProbe? window = null)
    {
        using var dx = origin.HasValue ? new DxgiCapture() : null;
        if (dx != null && Environment.GetEnvironmentVariable("AHK_PROBE_PREPARE") != "0")
        {
            long preparing = Stopwatch.GetTimestamp();
            if (!dx.PrepareTracking()) throw new Exception("tracking shader self-check failed");
            Console.WriteLine($"GPU preparation={Stopwatch.GetElapsedTime(preparing).TotalMilliseconds:F3}ms");
        }
        using var test = new Bitmap(320,72);
        using var g = Graphics.FromImage(test);
        var d = new WatchOps.Detector { Kind = "color", Color = "#00FF00", Tol = 12 };
        var tracker = new MultiTrack(3, 10);
        var blobs = new BlobSet();
        var gpuBlobs = new BlobSet();
        var gpuTracker = new MultiTrack(3, 10);
        var directTracker = new MultiTrack(3, 0);
        var seed = System.Text.Json.Nodes.JsonNode.Parse("""{"seed":[280,28,54],"maxStepPx":24}""")!;
        if (TwoConfirm) seed["confirmFrames"] = 2;
        var control = FollowProgram.Parse(seed, true);
        var direct = FollowProgram.Parse(seed, true);
        var adaptiveTracker = new MultiTrack(3, 30);
        bool slow = window?.paced == true;
        seed["leadFrames"] = slow ? 1 : 2;
        if (EarlyLead) seed["earlyLead"] = true;
        seed["alignPx"] = 2;
        seed["stages"] = System.Text.Json.Nodes.JsonNode.Parse("""
            [{"withinPx":12,"holdMs":8,"stepPx":24},{"withinPx":2,"holdMs":8,"stepPx":12}]
            """);
        var adaptive = FollowProgram.Parse(seed, true);
        int transitions = 0, completed = 0, verifiedReturns = 0;
        bool counted = false;
        adaptive.Stages!.Changed = (_, done) =>
        {
            transitions++;
            if (done) completed++;
        };
        seed["maxDecisionMs"] = 5;
        var limited = FollowProgram.Parse(seed, true);
        int late = 0;
        var alignTimes = new List<double>();
        long resumeAt = 0, sampleAt = 0;
        adaptive.AlignmentChanged = aligned =>
        {
            if (aligned && resumeAt != 0)
            {
                alignTimes.Add(Stopwatch.GetElapsedTime(resumeAt, sampleAt).TotalMilliseconds);
                resumeAt = 0;
            }
        };
        var magenta = new WatchOps.Detector { Kind = "color", Color = "#FF00FF", Tol = 12 };
        var adjusted = new List<double>();
        var restart = new List<double>();
        var pending = new List<double>();
        var presented = new List<double>();
        int resumeFrame = 0;
        var initial = new List<double>();
        int acquisitions = 0;
        int idleMoves = 0;
        var steady = new List<double>();
        var acknowledgement = new List<double>(500);
        int acknowledged = 0;
        int streak = 0, afterLoss = 0, tailAfterLoss = 0, tail = 0;
        var cyan = new WatchOps.Detector { Kind = "color", Color = "#00FFFF", Tol = 12 };
        var orange = new WatchOps.Detector { Kind = "color", Color = "#FFA500", Tol = 12 };
        int sign = 0, stops = 0;
        var errors = new List<double>();
        var baseline = new List<double>();
        var loop = new List<double>(500);
        var phases = new (long Copy, long Cpu, long Gpu, long Verify, long Control)[500];
        var cpuPhases = new (long Decode, long Score, long Associate)[500];
        var gpuTimes = new List<double>(500);
        int[] region = [origin.GetValueOrDefault().X, origin.GetValueOrDefault().Y, 320, 72];
        int previous = 0, crossings = 0, checkedIds = 0, mismatch = 0;
        int[] ids = new int[3];
        var times = new List<double>(500);
        using var process = Process.GetCurrentProcess();
        var cpuStart = process.TotalProcessorTime;
        int acquired = 0;
        // Production parity: the watcher thread runs AboveNormal; AHK_PROBE_REFLEX=1 applies LatencyMode.
        bool reflex = Environment.GetEnvironmentVariable("AHK_PROBE_REFLEX") == "1";
        System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.AboveNormal;
        nint mmcss = 0;
        if (reflex)
        {
            // LatencyMode is opt-in: switch both on unless the run sets them (ablations).
            if (Environment.GetEnvironmentVariable("AHK_REFLEX_MMCSS") == null) Environment.SetEnvironmentVariable("AHK_REFLEX_MMCSS", "1");
            if (Environment.GetEnvironmentVariable("AHK_REFLEX_THROTTLE") == null) Environment.SetEnvironmentVariable("AHK_REFLEX_THROTTLE", "0");
            LatencyMode.DisableThrottling();
            mmcss = LatencyMode.EnterReflexThread();
            LatencyMode.Arm(true);
        }
        Console.WriteLine($"Reflex mode={reflex} mmcss={mmcss != 0}");
        SpikeDiag.Calibrate();
        var diag = new SpikeDiag();
        var timer = Stopwatch.StartNew();
        while (times.Count < 500 && timer.Elapsed.TotalSeconds < 12)
        {
            try
            {
                if (dx != null && !dx.Acquire(20)) continue;
                diag.Begin();
                long start = Stopwatch.GetTimestamp();
                if (dx == null)
                {
                    Draw(g, previous + 1);
                    DrawObjects(g, previous + 1);
                }
                acquired++;
                double? gpuScore = null;
                ColorTrack.Blob? gpuSingle = null;
                long queued = 0, dispatch = 0;
                if (dx != null && Prefetch)
                {
                    dx.Prefetch(region);
                    queued = Stopwatch.GetTimestamp();
                    gpuScore = dx.TrackScore(region, d.Color!, d.Tol, out gpuSingle, gpuBlobs);
                    dispatch = Stopwatch.GetTimestamp() - queued;
                }
                using var live = dx?.Copy(origin!.Value.X, origin.Value.Y, 320, 72);
                long copied = Stopwatch.GetTimestamp();
                var image = live ?? test;
                int number = Decode(image);
                long decoded = Stopwatch.GetTimestamp();
                if (number == previous) continue;
                if (number < previous) throw new Exception("invalid frame ID");
                long at = dx == null ? number * Stopwatch.Frequency / 170 : start;
                double score = WatchOps.Score(d, image, true, out var single, blobs);
                long scored = Stopwatch.GetTimestamp();
                tracker.Update(blobs, at, 320, 72);
                cpuPhases[times.Count] = (decoded-copied, scored-decoded, Stopwatch.GetTimestamp()-scored);
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                if (dx != null)
                {
                    long gpuStart = Stopwatch.GetTimestamp();
                    if (!Prefetch) gpuScore = dx.TrackScore(region, d.Color!, d.Tol,
                        out gpuSingle, gpuBlobs);
                    gpuTracker.Update(gpuBlobs, at, 320, 72);
                    long gpuDone = Stopwatch.GetTimestamp();
                    gpuTimes.Add(Ms(gpuDone-gpuStart+dispatch));
                    if (gpuScore != score || gpuSingle != single || !blobs.SameAs(gpuBlobs))
                        throw new Exception("GPU and CPU object lists differ");
                    directTracker.Update(blobs, at, 320, 72);
                    adaptiveTracker.Update(blobs, at, 320, 72);
                    WatchOps.Score(magenta, image, true, out var a);
                    if (a == null) throw new Exception("missing adaptive marker");
                    WatchOps.Score(cyan, image, true, out var p);
                    WatchOps.Score(orange, image, true, out var q);
                    if (p == null || q == null || window == null) throw new Exception("missing feedback marker");
                    var shown = System.Threading.Volatile.Read(ref window.painted[number % window.painted.Length]);
                    if (shown == null || shown.Adaptive != a.Value.X || shown.Fixed != p.Value.X ||
                        shown.Direct != q.Value.X) throw new Exception("marker command readback mismatch");
                    if (shown.Source > acknowledged)
                    {
                        var timing = dx.FrameTiming();
                        if (timing.Present < shown.Issued) throw new Exception("marker timestamp mismatch");
                        acknowledgement.Add(Stopwatch.GetElapsedTime(shown.Issued, timing.Present).TotalMilliseconds);
                        acknowledged = shown.Source;
                    }
                    long now = Stopwatch.GetTimestamp();
                    var output = control.UpdateGroup(gpuTracker, at, now, p.Value.X, 28);
                    var reference = direct.UpdateGroup(directTracker, at, now, q.Value.X, 28);
                    sampleAt = at;
                    var dynamicOutput = adaptive.UpdateGroup(adaptiveTracker, at, now, a.Value.X, 28);
                    if (adaptive.Stages.Number == 2 && Math.Abs(dynamicOutput.Dx) > 12.00001)
                        throw new Exception("fine correction exceeded configured limit");
                    if (dynamicOutput.State != "following")
                    {
                        if (adaptive.Stages.Number != 1 || adaptive.Stages.Complete)
                            throw new Exception("stage persisted through loss");
                        counted = false;
                    }
                    var budgetOutput = limited.UpdateGroup(adaptiveTracker, at, now, a.Value.X, 28);
                    if (Stopwatch.GetElapsedTime(at, now).TotalMilliseconds >= 5)
                    {
                        late++;
                        if (budgetOutput.State == "following" || budgetOutput.Dx != 0 || budgetOutput.Dy != 0)
                            throw new Exception("late observation produced a correction");
                    }
                    if (output.State != reference.State || output.State != dynamicOutput.State)
                        throw new Exception("inconsistent target selection");
                    var prior = window.command;
                    window.command = new Command(number, Stopwatch.GetTimestamp(),
                        dynamicOutput.ApplyX(prior.Adaptive, a.Value.X),
                        output.ApplyX(prior.Fixed, p.Value.X),
                        reference.ApplyX(prior.Direct, q.Value.X));
                    if (dynamicOutput.State != "following" && (window.command.Adaptive != prior.Adaptive ||
                        window.command.Fixed != prior.Fixed || window.command.Direct != prior.Direct)) idleMoves++;
                    long end = Stopwatch.GetTimestamp();
                    phases[loop.Count] = (copied-start-dispatch, gpuStart-copied, gpuDone-gpuStart+dispatch, now-gpuDone, end-now);
                    loop.Add(Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
                    diag.End(loop.Count - 1, loop[^1], $"copy={Ms(phases[loop.Count - 1].Copy):F3} gpu={Ms(phases[loop.Count - 1].Gpu):F3}");

                    // Use the trajectory only to grade the visible result, never as controller input.
                    int offset = LeftPath(number) - 160;
                    if (sign == 0 && output.State == "confirming") sign = Math.Sign(offset);
                    if (Math.Abs(offset) <= 4 && sign != 0)
                    {
                        if (output.State != "lost" || output.Dx != 0 || reference.Dx != 0 || dynamicOutput.Dx != 0)
                            throw new Exception("correction during merge");
                        stops++;
                    }
                    if (output.State == "following")
                    {
                        int expectedX = 160 + sign * offset;
                        if (Math.Abs(expectedX - q.Value.X) >= 2 &&
                            Math.Sign(reference.Dx) != Math.Sign(expectedX - q.Value.X))
                            throw new Exception("followed wrong target");
                        errors.Add(Math.Abs(expectedX - p.Value.X));
                        baseline.Add(Math.Abs(expectedX - q.Value.X));
                        adjusted.Add(Math.Abs(expectedX - a.Value.X));
                        if (adaptive.Stages.Complete)
                        {
                            if (adjusted[^1] > 2) throw new Exception("false completion");
                            if (!counted && acquisitions > 1) verifiedReturns++;
                            counted = true;
                        }
                        if (streak == 0 && ++acquisitions > 1) { resumeAt = at; resumeFrame = number; }
                        bool resuming = streak++ < 3;
                        if (resuming && acquisitions > 1)
                            (shown.Source < resumeFrame ? pending : presented).Add(adjusted[^1]);
                        (!resuming ? steady : acquisitions == 1 ? initial : restart).Add(adjusted[^1]);
                        if (resuming) afterLoss++;
                        if (adjusted[^1] >= 12)
                        {
                            tail++;
                            if (resuming) tailAfterLoss++;
                        }
                    }
                    else streak = 0;
                }
                int x = LeftPath(number);
                if (previous != 0 && (LeftPath(previous) < 160) != (x < 160)) crossings++;
                previous = number;
                if (Math.Abs(x - 160) <= 4) continue; // two touching squares make one region
                var seen = tracker.Snapshot(at);
                int expected = ThirdVisible(number, slow) ? 3 : 2;
                if (seen.Count != expected)
                {
                    if (mismatch++ == 0) Console.WriteLine($"First mismatch frame={number} expected={expected} seen={seen.ToJsonString()}");
                    continue;
                }
                foreach (var item in seen)
                {
                    int slot = item!["y"]!.GetValue<double>() > 40 ? 2 :
                        item["x"]!.GetValue<double>() == x ? 0 : 1;
                    int id = item["id"]!.GetValue<int>();
                    if (ids[slot] == 0) ids[slot] = id;
                    if (ids[slot] != id && mismatch++ == 0)
                        Console.WriteLine($"First mismatch frame={number} slot={slot} expectedId={ids[slot]} seen={seen.ToJsonString()}");
                    ++checkedIds;
                }
            }
            finally { dx?.Release(); }
        }
        timer.Stop();
        times.Sort();
        if (gpuTimes.Count == 500)
        {
            process.Refresh();
            Console.WriteLine($"Prefetch={Prefetch} acquired={acquired} processCPU={(process.TotalProcessorTime-cpuStart).TotalMilliseconds/500:F3}ms/update");
            Console.WriteLine(SpikeDiag.Stats(loop));
            foreach (var s in diag.Slow) Console.WriteLine(s);
            Console.WriteLine($"SPIKECAUSE gc={diag.Gc} jit={diag.Jit} preempt={diag.Preempt} busy={diag.Busy}");
            int copyLate = 0, gpuLate = 0, otherLate = 0;
            for (int i = 0; i < loop.Count; i++)
            {
                if (loop[i] <= 5) continue;
                var p = phases[i];
                if (Math.Max(p.Copy, p.Gpu) < Math.Max(p.Cpu, Math.Max(p.Verify, p.Control))) otherLate++;
                else if (p.Copy >= p.Gpu) copyLate++;
                else gpuLate++;
            }
            Console.WriteLine($"Over5 largest phase copy={copyLate} gpu={gpuLate} other={otherLate}");
            gpuTimes.Sort();
            Console.WriteLine($"Marker updates={times.Count/timer.Elapsed.TotalSeconds:F1}Hz leadFrames={seed["leadFrames"]}");
            Console.WriteLine($"Idle moves={idleMoves}");
            Console.WriteLine($"Stages changes={transitions} completed={completed} verifiedReturns={verifiedReturns}/{acquisitions-1}");
            if (verifiedReturns == 0) throw new Exception("no verified recovery");
            if (limited.Snapshot()["lateObservations"]!.GetValue<long>() != late)
                throw new Exception("late observation count mismatch");
            Console.WriteLine($"Budget guard late={late} of 500");
            if (idleMoves != 0 || alignTimes.Count == 0) throw new Exception("invalid feedback recovery");
            Console.WriteLine($"Alignment 2px twice n={alignTimes.Count}/{acquisitions-1} p50/p95={Ranks(alignTimes)}ms");
            if (errors.Count < 350 || stops < 3) throw new Exception("incomplete closed loop");
            errors.Sort();
            baseline.Sort();
            adjusted.Sort();
            int worst = 0;
            for (int i = 1; i < loop.Count; i++) if (loop[i] > loop[worst]) worst = i;
            var phase = phases[worst];
            var cpu = cpuPhases[worst];
            Console.WriteLine($"CPU split worst decode={Ms(cpu.Decode):F3} score={Ms(cpu.Score):F3} associate={Ms(cpu.Associate):F3}ms");
            Console.WriteLine($"First frame={loop[0]:F3}ms gpu={Ms(phases[0].Gpu):F3}ms");
            Console.WriteLine($"Worst sample={worst+1} total={loop[worst]:F3}ms copy={Ms(phase.Copy):F3} cpu={Ms(phase.Cpu):F3} gpu={Ms(phase.Gpu):F3} verify={Ms(phase.Verify):F3} control={Ms(phase.Control):F3} over5AfterFirst={loop.GetRange(1,499).FindAll(t=>t>5).Count}");
            loop.Sort();
            int mid = (errors.Count-1)/2, high = (errors.Count*95-1)/100;
            Console.WriteLine($"Selected ID n={errors.Count} stopped={stops} direct p50/p95={baseline[mid]}/{baseline[high]}px predicted={errors[mid]}/{errors[high]}px adaptive={adjusted[mid]}/{adjusted[high]}px triple loop p95={loop[474]:F3}ms over5={loop.FindAll(v=>v>5).Count}");
            Console.WriteLine($"Adaptive errors >=12px: {tailAfterLoss}/{tail} during first three following samples (n={afterLoss})");
            static string Ranks(List<double> values)
            {
                if (values.Count == 0) throw new Exception("empty measurement");
                values.Sort();
                return $"{values[(values.Count-1)/2]:F2}/{values[(values.Count*95-1)/100]:F2}";
            }
            Console.WriteLine($"Feedback p50/p95 initial=[{string.Join(",", initial)}]px restart={Ranks(restart)}px n={restart.Count} steady={Ranks(steady)}px command-to-present={Ranks(acknowledgement)}ms n={acknowledgement.Count}");
            Console.WriteLine($"Restart confirm={(TwoConfirm ? 2 : 3)} early={EarlyLead} pending={Ranks(pending)}px n={pending.Count} presented={(presented.Count > 0 ? Ranks(presented) : "none")}px n={presented.Count}");
            Console.WriteLine($"GPU points + association: n=500 p50={gpuTimes[249]:F3} p95={gpuTimes[474]:F3} p99={gpuTimes[494]:F3}ms");
        }
        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        if (times.Count != 500 || crossings < 2 || checkedIds == 0) throw new Exception("incomplete multi probe");
        Console.WriteLine($"Multi live={dx != null} frames={times.Count} crossings={crossings} checked={checkedIds} mismatches={mismatch} p95={times[474]:F3}ms");
        if (mismatch != 0) throw new Exception("track association mismatch");
        Console.WriteLine("MULTI_TRACK_OK");
    }

    internal static void CheckObjectLifetime()
    {
        CheckAssignment();
        long At(int ms) => ms * Stopwatch.Frequency / 1000;
        int found = 0, lost = 0;
        var tracker = new MultiTrack(8, 10);
        tracker.VisibilityChanged = (_, visible) => { if (visible) found++; else lost++; };
        var objects = new BlobSet();
        objects.Add(new(1,1,3));
        for (int i = 0; i < 10; i++) objects.Add(new(10*i, 1, 4+i));
        if (objects.Count != 8 || objects[7].Area != 6) throw new Exception("largest eight");
        tracker.Update(objects, At(1), 128, 24);
        tracker.Update(objects, At(7), 128, 24);
        if (tracker.Snapshot(At(7)).Count != 8 || found != 8 || lost != 0) throw new Exception("duplicate events");
        tracker.Update(null, At(12), 128, 24);
        if (tracker.Snapshot(At(12)).Count != 0 || lost != 8) throw new Exception("ghost objects");
        tracker.Update(objects, At(15), 128, 24);
        if (tracker.Snapshot(At(15))[0]!["id"]!.GetValue<int>() != 1 || found != 16) throw new Exception("short occlusion");
        tracker.Update(objects, At(120), 128, 24);
        if (tracker.Snapshot(At(120))[0]!["id"]!.GetValue<int>() != 9 || lost != 16) throw new Exception("expired IDs");
        tracker.Reset();
        if (lost != 24 || tracker.Snapshot(At(121)).Count != 0) throw new Exception("anchor reset");

        // Short/long delivery intervals just before two approaching markers merge.
        var jitter = new MultiTrack(2, 10);
        int[] ms = [1, 18, 35, 52, 55, 84, 101, 118, 135, 152];
        int selected = 0;
        for (int i = 0; i < ms.Length; ++i)
        {
            int x = 188 - 4 * i;
            objects.Clear();
            if (Math.Abs(x - 160) <= 4) objects.Add(new(160, 28, x == 160 ? 81 : 153));
            else
            {
                objects.Add(new(Math.Min(x, 320-x), 28, 81));
                objects.Add(new(Math.Max(x, 320-x), 28, 81));
            }
            long t = At(ms[i]);
            jitter.Update(objects, t, 320, 72);
            var point = jitter.Select(t, 188, 28, 5, ref selected);
            if (Math.Abs(x - 160) <= 4 ? point != null : point?.X != x)
                throw new Exception($"jitter crossing expected x={x} got={point?.X}");
        }
    }

    private static void CheckAssignment()
    {
        // Independent full-table reference, including original tie ordering.
        var rng = new Random(374);
        for (int rows = 0; rows <= 8; rows++)
        for (int n = 0; n <= 8; n++)
        for (int trial = 0; trial < 12; trial++)
        {
            int states = 1 << n;
            int used = trial == 0 ? 0 : rng.Next(states);
            var d = new double[rows*n];
            for (int k = 0; k < d.Length; k++)
                d[k] = rng.Next(4) == 0 ? double.PositiveInfinity : rng.Next(7) / 4.0;
            var actual = new int[rows];
            MultiTrack.Assign(d, n, used, actual);
            var costs = new double[rows+1, states];
            var picks = new int[rows, states];
            for (int i = rows-1; i >= 0; i--)
            for (int mask = 0; mask < states; mask++)
            {
                costs[i,mask] = 16 + costs[i+1,mask];
                picks[i,mask] = -1;
                for (int j = 0; j < n; j++)
                {
                    if ((mask & (1<<j)) != 0) continue;
                    double cost = d[i*n+j] + costs[i+1,mask | (1<<j)];
                    if (cost >= costs[i,mask]) continue;
                    costs[i,mask] = cost;
                    picks[i,mask] = j;
                }
            }
            for (int i = 0; i < rows; i++)
            {
                if (actual[i] != picks[i,used]) throw new Exception("assignment differs from full table");
                if (actual[i] >= 0) used |= 1 << actual[i];
            }
        }
    }
}
