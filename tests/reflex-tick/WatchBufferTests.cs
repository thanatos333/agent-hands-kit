using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using DesktopAgent;

internal static class WatchBufferTests
{
    internal static void Run(bool measure)
    {
        var storage = new WatchOps.WatchBuffers();
        var source = new List<WatchOps.Watch>();
        int captures = 0;
        var frame = new ReflexTick((_,_,w,h) => { captures++; return new Bitmap(w,h); });
        int[] rect = [0,0,4,4];
        for (int pass = 0; pass < 3; pass++)
        {
            try
            {
                using var buffers = storage;
                using var current = frame;
                if (buffers.Watches.Count + buffers.Scores.Count + buffers.Crops.Count != 0 ||
                    current.Contains(rect) || !buffers.First("A") || buffers.First("A") || !buffers.First("a"))
                    throw new Exception("watch state leaked between ticks");
                buffers.Watches.Add(new() { Det = "A" });
                buffers.Scores["A"] = 1;
                var image = current.Get(rect, out long at);
                buffers.Crops["A"] = (image, at);
                if (image != current.Get(rect) || captures != pass+1) throw new Exception("wrong frame lifetime");
                if (pass == 1) throw new OperationCanceledException();
            }
            catch (OperationCanceledException) when (pass == 1) { }
        }
        if (!measure) return;
        foreach (int n in new[] {1, 8})
        {
            source.Clear();
            for (int i = 0; i < n; ++i) source.Add(new() { Det = (i % 4).ToString() });
            Measure("baseline", Baseline);
            Measure("reuse", Reuse);
        }
        Console.WriteLine("WATCH_BUFFERS_OK");

        // Replay the bookkeeping of a score-only tick at checkpoint 9573293.
        int Baseline()
        {
            var ws = source.ToList();
            var timer = Stopwatch.StartNew();
            using var current = new ReflexTick(NoCapture);
            var scores = new Dictionary<string,double>();
            var crops = new Dictionary<string,(Bitmap,long)>();
            foreach (string det in ws.Select(w => w.Det).Distinct()) scores[det] = 1;
            timer.Stop();
            return scores.Count + crops.Count;
        }
        static Bitmap NoCapture(int x, int y, int w, int h) => throw new Exception("unexpected capture");
        int Reuse()
        {
            using var buffers = storage;
            buffers.Watches.AddRange(source);
            long start = Stopwatch.GetTimestamp();
            using var current = frame;
            foreach (var watch in buffers.Watches)
                if (buffers.First(watch.Det)) buffers.Scores[watch.Det] = 1;
            _ = Stopwatch.GetElapsedTime(start);
            return buffers.Scores.Count + buffers.Crops.Count;
        }
        void Measure(string label, Func<int> run)
        {
            for (int i = 0; i < 10000; i++) run();
            const int count = 100000;
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            int sum = 0;
            for (int i = 0; i < count; i++) sum += run();
            double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / count;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (sum != count*Math.Min(source.Count,4) || (label == "reuse" && bytes != 0))
                throw new Exception($"watch buffer regression {label}: {sum} scores, {bytes} bytes");
            Console.WriteLine($"watches={source.Count} {label} {bytes/count}B/tick {ns:F1}ns/tick");
        }
    }
}
