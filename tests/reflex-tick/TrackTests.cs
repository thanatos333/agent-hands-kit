using DesktopAgent;
using System;
using System.Diagnostics;
using System.Drawing;

internal static class TrackTests
{
    internal static void Run()
    {
        static void Check(bool ok, string what)
        {
            if (!ok) throw new Exception(what);
        }
        Check(DesktopOps.ParseHex(" ##aB01fF ") == (171, 1, 255), "hex whitespace and case");
        try { DesktopOps.ParseHex("#zz00ff"); throw new Exception("invalid color accepted"); }
        catch (FormatException) { }
        var random = new Random(726);
        foreach (int width in new[] { 1, 7, 8, 9, 15, 16, 17, 63, 65 })
        foreach (int tol in new[] { -1, 0, 1, 12, 127, 254, 255, 256 })
        {
            const int height = 5;
            int stride = width * 4 + 4;
            var pixels = new byte[stride * height];
            random.NextBytes(pixels);
            var expected = new byte[(width + 2) * (height + 2)];
            int hits = 0;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + 4 * x;
                if ((x + y) % 3 == 0)
                {
                    pixels[i] = (byte)Math.Clamp(tol + y % 2, 0, 255);
                    pixels[i+1] = 123;
                    pixels[i+2] = 255;
                }
                if (pixels[i] > tol || Math.Abs(pixels[i+1] - 123) > tol || 255 - pixels[i+2] > tol) continue;
                expected[(y+1)*(width+2)+x+1] = 1;
                hits++;
            }
            var actual = new byte[expected.Length];
            Check(ColorTrack.Count(pixels, stride, width, height, (255,123,0), tol) == hits &&
                ColorTrack.Count(pixels, stride, width, height, (255,123,0), tol, actual) == hits &&
                actual.AsSpan().SequenceEqual(expected), $"BGRA count and mask width={width} tol={tol}");
        }
        var detector = new WatchOps.Detector { Kind = "color", Color = "#FFFFFF", Tol = 0 };
        using var img = new Bitmap(64, 32);
        using var g = Graphics.FromImage(img);
        g.Clear(Color.Black);
        g.FillRectangle(Brushes.White, 0, 0, 5, 5);
        g.FillRectangle(Brushes.White, 63, 0, 1, 4);
        var score = WatchOps.Score(detector, img, true, out var point);
        Check(point == new ColorTrack.Blob(2, 2, 25), "boundary and noise");
        Check(score == WatchOps.Score(detector, img), "preserve fire score");
        g.FillRectangle(Brushes.White, 32, 12, 5, 5);
        WatchOps.Score(detector, img, true, out var ambiguous);
        Check(ambiguous == null, "two similar targets");
        g.Clear(Color.Black);
        WatchOps.Score(detector, img, true, out var missing);
        Check(missing == null, "occlusion");
        var track = new ColorTrack(10);
        long Ms(int n) => Stopwatch.Frequency * n / 1000;
        ColorTrack.Estimate? result = null;
        foreach (int ms in new[] { 0, 5, 12, 18, 23, 28, 33 })
            result = track.Update(new(ms, 30 - 0.5*ms, 25), Ms(ms), 64, 32);
        Check(result is { Samples: 6 } r && Math.Abs(r.FutureX-43)<1e-4 && Math.Abs(r.FutureY-8.5)<1e-4, "irregular cadence");
        Check(track.Snapshot(Ms(34)) != null && track.Snapshot(Ms(133)) == null, "stale observations");
        Check(track.Update(null, Ms(35), 64, 32) == null && track.Snapshot(Ms(35)) == null, "loss clears state");
        Check(track.Update(point, Ms(36), 64, 32) is { Samples: 1, FutureX: 2 }, "no stale velocity");
        Check(track.Update(new(60, 11, 25), Ms(37), 64, 32) is { Samples: 1 }, "discontinuity");
        track.Update(new(61, 11, 25), Ms(38), 64, 32);
        Check(track.Update(new(62, 11, 25), Ms(39), 64, 32) is { FutureX: 63 }, "bounded prediction");
        var w = new WatchOps.Watch { Id = "follow", Det = "marker", Shadow = true, Track = new(10) };
        long since = WatchOps.NextSeq;
        w.Observe(null);
        w.Observe(point, Ms(1), 64, 32);
        w.Observe(point, Ms(7), 64, 32);
        w.Observe(null);
        w.Observe(null);
        w.Observe(point, Ms(20), 64, 32);
        var events = WatchOps.Events(since)["events"]!.AsArray();
        Check(events.Count == 3 && events[0]!["type"]!.GetValue<string>() == "track-found"
            && events[1]!["type"]!.GetValue<string>() == "track-lost"
            && events[2]!["id"]!.GetValue<string>() == "follow", "transition events only");
        var request = System.Text.Json.Nodes.JsonNode.Parse("""
            {"timeoutMs":0,"any":[{"event":{"type":"track-lost","id":"follow"}},
                                 {"event":{"type":"track-found","id":"follow"}}]}
            """)!.AsObject();
        request["since"] = since;
        foreach (var winner in new[] { 1, 0, 1 })
        {
            var notification = WatchOps.EventLog.Read(request, true);
            Check((int?)notification["matched"] == winner, "watch event choice in publication order");
            request["since"] = (long)notification["next"]!;
        }
        Check((bool?)WatchOps.EventLog.Read(request, true)["met"] == false, "watch event cursor drains once");

        var rng = new Random(107);
        for (int i = 0; i < 30; i++)
        {
            g.Clear(Color.Black);
            for (int j = 0; j < 50; j++)
                g.FillRectangle(Brushes.White, rng.Next(64), rng.Next(32), rng.Next(1,12), rng.Next(1,8));
            var cpuList = new BlobSet();
            var sparseList = new BlobSet();
            Check(WatchOps.Score(detector, img, true, out var expected, cpuList) == WatchOps.Score(detector, img), "fraction parity");
            var points = new System.Collections.Generic.List<uint>();
            for (int y = 0; y < img.Height; y++)
                for (int x = 0; x < img.Width; x++)
                    if (img.GetPixel(x,y).R == 255) points.Add((uint)((y << 16) | x));
            uint[] shuffled = points.ToArray();
            rng.Shuffle(shuffled);
            Check(ColorTrack.Locate(shuffled, 64, 32, sparseList) == expected && sparseList.SameAs(cpuList),
                "sparse component list parity");
            Check(ColorTrack.Sparse(shuffled, sparseList) == expected && sparseList.SameAs(cpuList),
                "sorted point component list parity");
        }
        using var sample = new Bitmap(520, 170);
        using var canvas = Graphics.FromImage(sample);
        canvas.FillRectangle(Brushes.White, 250, 80, 12, 12);
        var times = new double[500];
        for (int i = -50; i < times.Length; ++i)
        {
            long start = Stopwatch.GetTimestamp();
            WatchOps.Score(detector, sample, true, out var found);
            if (i >= 0) times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Check(found is { Area: 144 }, "stable region");
        }
        Array.Sort(times);
        Console.WriteLine($"Color score + component (520x170) p50={times[249]:F3} p95={times[474]:F3}ms");
        foreach (int side in new[] { 8, 24, 44 })
        {
            uint[] corners = new uint[2 * side * side];
            for (int i = 0; i < side * side; ++i)
            {
                corners[i] = (uint)((i / side << 16) | (i % side));
                corners[i + side * side] = ((1439u << 16) | 2559u) - corners[i];
            }
            var set = new BlobSet();
            for (int i = -50; i < times.Length; ++i)
            {
                rng.Shuffle(corners);
                long start = Stopwatch.GetTimestamp();
                var best = ColorTrack.Locate(corners, 2560, 1440, set);
                if (i >= 0) times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                double offset = (side - 1) / 2.0;
                Check(best == null && set.Count == 2 &&
                    set[0] == new ColorTrack.Blob(offset, offset, side * side) &&
                    set[1] == new ColorTrack.Blob(2559-offset, 1439-offset, side * side),
                    "distant equal regions in scan order");
            }
            Array.Sort(times);
            Console.WriteLine($"Corner points={corners.Length} p50={times[249]:F3} p95={times[474]:F3}ms");
        }
        CheckLargeRegions();
        Console.WriteLine("COLOR_TRACK_OK");
    }

    private static void CheckLargeRegions()
    {
        // The last three columns use the scalar tail on AVX2 machines.
        const int w = 1027, h = 520, stride = w*4+12;
        var pixels = new byte[h*stride];
        var objects = new BlobSet();
        foreach (int area in new[] { 4, 4095, 4096, 4097, 4108, 4110, 0 })
        {
            Array.Clear(pixels);
            long sumX = 0, sumY = 0;
            for (int i = 0; i < area; i++)
            {
                int x = i % w, y = i / w;
                pixels[y*stride+x*4+2] = 255;
                sumX += x;
                sumY += y;
            }
            var fraction = ColorTrack.Measure(pixels,stride,w,h,(255,0,0),0,out var blob,objects);
            ColorTrack.Blob? expected = area == 0 ? null : new((double)sumX/area,(double)sumY/area,area);
            if (fraction != area/(double)(w*h) || blob != expected || objects.Count != (area == 0 ? 0 : 1) ||
                (area != 0 && objects[0] != expected)) throw new Exception($"point overflow area={area}");
        }
        // Put exactly 4096 hits before the first scalar-tail hit.
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 1024; x++) pixels[y*stride+x*4+2] = 255;
        pixels[3*stride+1024*4+2] = 255;
        pixels[(h-1)*stride+(w-1)*4+2] = 255;
        if (ColorTrack.Measure(pixels,stride,w,h,(255,0,0),0,out var found,objects) != 4098d/(w*h)
            || found?.Area != 4097 || objects.Count != 1) throw new Exception("scalar tail overflow");
    }
}
