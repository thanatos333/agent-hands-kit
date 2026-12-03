using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static DesktopAgent.WatchOps;

namespace DesktopAgent;

/// <summary>
/// v1.7 guided build flow for detectors (design/ai-onboarding.md 4.4) and the registry tools (4.2):
/// record (is the thing visible at all?), suggest (rect/template/key color from one frame), label (score a recording,
/// contact sheet, hardest frames first), review (label shadow-trial fires; arms the detector), report (HTML for
/// humans), export/import (rights never travel).
/// </summary>
internal static class DetectorTools
{
    public static string RecDir => Path.Combine(Server.BaseDir, "recordings");
    private static readonly object RecLock = new();
    private static readonly Dictionary<string, Thread> Running = new(StringComparer.OrdinalIgnoreCase);

    // ================================================================ record
    public static JsonNode Record(JsonObject req)
    {
        string name = req["name"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector record needs a name");
        CheckId(name);
        string? anchor = req["anchor"]?.GetValue<string>();
        int[]? rect = IntArr(req["rect"], 4);
        if (req["det"]?.GetValue<string>() is string detId)
        {
            lock (DetLock) { var d = Get(detId); anchor ??= d.Anchor; rect ??= (int[])d.Rect.Clone(); }
        }
        if (rect == null) throw new AgentError("BAD_ARGUMENT", "detector record needs --rect x,y,w,h (client-relative with --anchor) or --det <id>");
        if (anchor != null) Anchor.Require(anchor);
        int every = Math.Clamp(req["everyMs"]?.GetValue<int>() ?? 200, 50, 10000);
        int forSec = Math.Clamp(req["forSec"]?.GetValue<int>() ?? 60, 1, 1800);
        int max = Math.Min(3000, forSec * 1000 / every + 1);
        string dir = Path.Combine(RecDir, name);
        lock (RecLock)
        {
            if (Running.TryGetValue(name, out var th) && th.IsAlive)
                throw new AgentError("BAD_ARGUMENT", $"recording '{name}' is still running", "detector recordings");
            if (Directory.Exists(dir) && Directory.GetFiles(dir, "f-*.png").Length > 0)
                dir = Path.Combine(RecDir, name = $"{name}-{DateTime.Now:HHmmss}");
            Directory.CreateDirectory(dir);
            var meta = new JsonObject
            {
                ["name"] = name, ["anchor"] = anchor, ["rect"] = new JsonArray(rect.Select(v => (JsonNode)v).ToArray()),
                ["everyMs"] = every, ["forSec"] = forSec, ["started"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"), ["done"] = false,
            };
            File.WriteAllText(Path.Combine(dir, "recording.json"), meta.ToJsonString(JsonOpts));
            string recName = name, recDir = dir; int[] r = rect; string? a = anchor;
            var t = new Thread(() => RecordLoop(recName, recDir, r, a, every, max, meta)) { IsBackground = true, Name = "record-" + name };
            Running[name] = t;
            t.Start();
        }
        return new JsonObject
        {
            ["recording"] = name, ["dir"] = dir, ["frames"] = max, ["everyMs"] = every, ["forSec"] = forSec,
            ["next"] = $"do the real task now (the recording runs {forSec}s in the background); then: detector label {name} --det <id>  (or detector suggest --from <a frame with the thing> --point x,y)",
        };
    }

    private static void RecordLoop(string name, string dir, int[] rect, string? anchor, int every, int max, JsonObject meta)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int saved = 0, missed = 0;
        using var index = new StreamWriter(Path.Combine(dir, "index.jsonl"), append: true);
        for (int i = 0; i < max; i++)
        {
            double wait = i * (double)every - sw.Elapsed.TotalMilliseconds;
            if (wait > 0) Thread.Sleep((int)wait);
            try
            {
                int[]? s = Anchor.ScreenRect(rect, anchor);
                if (s == null) { missed++; continue; }
                using var b = DesktopOps.CaptureBitmap(s[0], s[1], s[2], s[3]);
                string file = $"f-{i:D5}.png";
                b.Save(Path.Combine(dir, file), ImageFormat.Png);
                var (_, _, proc, title) = DesktopOps.ForegroundInfo();
                index.WriteLine(new JsonObject { ["i"] = i, ["ms"] = sw.ElapsedMilliseconds, ["file"] = file, ["fg"] = proc + ": " + title }.ToJsonString());
                saved++;
            }
            catch { missed++; }
        }
        meta["done"] = true; meta["saved"] = saved; meta["missed"] = missed; meta["ended"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        try { File.WriteAllText(Path.Combine(dir, "recording.json"), meta.ToJsonString(JsonOpts)); } catch { }
        AddEvent(new JsonObject { ["type"] = "recording-done", ["name"] = name, ["saved"] = saved, ["missed"] = missed, ["dir"] = dir });
    }

    public static JsonNode Recordings()
    {
        var arr = new JsonArray();
        if (Directory.Exists(RecDir))
            foreach (var d in Directory.GetDirectories(RecDir).OrderBy(x => x))
            {
                string mf = Path.Combine(d, "recording.json");
                if (!File.Exists(mf)) continue;
                var m = JsonNode.Parse(File.ReadAllText(mf)) as JsonObject ?? new JsonObject();
                m["frames"] = Directory.GetFiles(d, "f-*.png").Length;
                m["dir"] = d;
                arr.Add(m);
            }
        return new JsonObject { ["recordings"] = arr, ["dir"] = RecDir };
    }

    private static (string Dir, JsonObject Meta) Rec(string name)
    {
        string dir = Path.Combine(RecDir, name);
        string mf = Path.Combine(dir, "recording.json");
        if (!File.Exists(mf)) throw new AgentError("RECORDING_NOT_FOUND", $"no recording '{name}'", "detector recordings", new JsonObject { ["name"] = name });
        return (dir, (JsonNode.Parse(File.ReadAllText(mf)) as JsonObject)!);
    }

    // ================================================================ suggest
    /// <summary>Propose a detector from one frame where the thing is visible: key color (the most frequent color that
    /// is clearly not the background around the point), a tight template rect around it, and a detector rect with
    /// slack. Coordinates come back in the frame's space plus --origin (screen, or client with --anchor); a frame from
    /// a recording knows its own origin and anchor.</summary>
    public static JsonNode Suggest(JsonObject req)
    {
        string from = req["from"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector suggest needs --from <png>");
        if (!File.Exists(from)) throw new AgentError("BAD_ARGUMENT", $"no file {from}");
        string? anchor = req["anchor"]?.GetValue<string>();
        int ox = 0, oy = 0;
        string recMeta = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(from))!, "recording.json");
        if (File.Exists(recMeta) && JsonNode.Parse(File.ReadAllText(recMeta)) is JsonObject rm)
        {   // a recording frame: its rect is its origin, its anchor is ours
            var rr = IntArr(rm["rect"], 4)!; ox = rr[0]; oy = rr[1];
            anchor ??= rm["anchor"]?.GetValue<string>();
        }
        if (IntArr(req["origin"], 2) is int[] o) { ox = o[0]; oy = o[1]; }
        using var src = new Bitmap(from);
        int W = src.Width, H = src.Height;
        int px, py;
        if (IntArr(req["point"], 2) is int[] p) { px = p[0] - ox; py = p[1] - oy; }
        else if (W <= 400 && H <= 200) { px = W / 2; py = H / 2; }
        else throw new AgentError("BAD_ARGUMENT", "a large frame needs --point x,y on the thing (same coordinates as the output: origin + image pixel)");
        if (px < 0 || py < 0 || px >= W || py >= H) throw new AgentError("BAD_ARGUMENT", $"--point is outside the image ({W}x{H} at origin {ox},{oy})");
        var win = Rectangle.Intersect(new Rectangle(px - 90, py - 28, 180, 56), new Rectangle(0, 0, W, H));
        var (buf, stride) = Bytes(src);
        var hist = new Dictionary<int, (int N, long R, long G, long B)>();
        for (int y = win.Top; y < win.Bottom; y++)
            for (int x = win.Left; x < win.Right; x++)
            {
                int i = y * stride + x * 4; int b = buf[i], g = buf[i + 1], r = buf[i + 2];
                int k = (r >> 4) << 8 | (g >> 4) << 4 | (b >> 4);
                hist.TryGetValue(k, out var e); hist[k] = (e.N + 1, e.R + r, e.G + g, e.B + b);
            }
        var ordered = hist.OrderByDescending(kv => kv.Value.N).Select(kv => (C: (R: (int)(kv.Value.R / kv.Value.N), G: (int)(kv.Value.G / kv.Value.N), B: (int)(kv.Value.B / kv.Value.N)), kv.Value.N)).ToList();
        var bg = ordered[0].C;
        static int Dist((int R, int G, int B) a, (int R, int G, int B) b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
        // nearest distinctive color to the point: prefer the color under/near the point if it is not background
        (int R, int G, int B)? key = null;
        for (int rad = 0; rad <= 12 && key == null; rad += 2)
            for (int dy = -rad; dy <= rad && key == null; dy++)
                for (int dx = -rad; dx <= rad && key == null; dx++)
                {
                    int x = px + dx, y = py + dy;
                    if (x < 0 || y < 0 || x >= W || y >= H) continue;
                    int i = y * stride + x * 4; var c = (R: (int)buf[i + 2], G: (int)buf[i + 1], B: (int)buf[i]);
                    if (Dist(c, bg) > 70) key = ordered.Where(oc => Dist(oc.C, c) <= 40).OrderByDescending(oc => oc.N).Select(oc => oc.C).FirstOrDefault(c);
                }
        key ??= ordered.Skip(1).Where(oc => Dist(oc.C, bg) > 70).Select(oc => ((int R, int G, int B)?)oc.C).FirstOrDefault();
        if (key == null)
            throw new AgentError("BAD_ARGUMENT", "no color near the point stands out from the background; is the thing visible in this frame?",
                "pick a frame where it is visible (detector record, then look at the frames), or define a color detector by hand (pixel x y)");
        // anti-aliased edges are mixtures of text and background: among the colors close to the candidate, the core
        // color is the one farthest from the background (seen in the gym: edge #9AA144 picked instead of core #C8D246)
        var cand = key.Value;
        key = ordered.Where(oc => oc.N >= 3 && Dist(oc.C, cand) <= 80 && Dist(oc.C, bg) > 70)
                     .OrderByDescending(oc => Dist(oc.C, bg)).Select(oc => ((int R, int G, int B)?)oc.C).FirstOrDefault() ?? cand;
        var k0 = key.Value;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1, hits = 0;
        for (int y = win.Top; y < win.Bottom; y++)
            for (int x = win.Left; x < win.Right; x++)
            {
                int i = y * stride + x * 4;
                if (Dist((buf[i + 2], buf[i + 1], buf[i]), k0) <= 48)
                { hits++; minX = Math.Min(minX, x); minY = Math.Min(minY, y); maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y); }
            }
        var tpl = Rectangle.Intersect(Rectangle.FromLTRB(minX - 2, minY - 2, maxX + 3, maxY + 3), new Rectangle(0, 0, W, H));
        var det = Rectangle.Intersect(Rectangle.Inflate(tpl, 16, 12), new Rectangle(0, 0, W, H));
        string hex = DesktopOps.Hex(k0.R, k0.G, k0.B);
        Directory.CreateDirectory(Server.ShotsDir);
        string tplFile = Path.Combine(Server.ShotsDir, $"suggest-{DateTime.Now:yyyyMMdd-HHmmss}-template.png");
        using (var crop = src.Clone(tpl, PixelFormat.Format32bppArgb)) crop.Save(tplFile, ImageFormat.Png);
        string R(Rectangle r) => $"{r.X + ox},{r.Y + oy},{r.Width},{r.Height}";
        string anc = anchor != null ? $" --anchor {anchor}" : "";
        return new JsonObject
        {
            ["keyColor"] = hex, ["background"] = DesktopOps.Hex(bg.R, bg.G, bg.B), ["keyPixels"] = hits,
            ["templateRect"] = R(tpl), ["rect"] = R(det), ["templateFile"] = tplFile,
            ["coordinates"] = anchor != null ? $"client-relative to '{anchor}'" : (ox == 0 && oy == 0 ? "image pixels (pass --origin x,y if the image is not at screen 0,0)" : "screen"),
            ["next"] = $"detector add <id> --recipe text-prompt{anc} --rect {R(det)} --template {tplFile} --key-color {hex} --meaning \"...\" --not-meaning \"...\"",
            ["check"] = "the template file should show only the thing (open it); if it caught neighbours, pass a --point closer to its center",
        };
    }

    // ================================================================ label
    public static JsonNode Label(JsonObject req)
    {
        string name = req["name"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector label needs a recording name");
        string detId = req["det"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector label needs --det <id>");
        var (dir, meta) = Rec(name);
        Detector d;
        lock (DetLock) d = Get(detId);
        var rr = IntArr(meta["rect"], 4)!;
        string? ra = meta["anchor"]?.GetValue<string>();
        if (!string.Equals(ra ?? "", d.Anchor ?? "", StringComparison.OrdinalIgnoreCase))
            throw new AgentError("BAD_ARGUMENT", $"recording anchor '{ra}' differs from detector anchor '{d.Anchor}'", "record again with --det " + detId);
        var cr = new Rectangle(d.Rect[0] - rr[0], d.Rect[1] - rr[1], d.Rect[2], d.Rect[3]);
        if (cr.X < 0 || cr.Y < 0 || cr.Right > rr[2] || cr.Bottom > rr[3])
            throw new AgentError("RECT_OUTSIDE_IMAGE", $"the detector rect is not inside the recorded rect {string.Join(",", rr)}", $"detector record {name}2 --det {detId}");
        string labelsFile = Path.Combine(dir, $"labels-{detId}.json");
        var files = Directory.GetFiles(dir, "f-*.png").OrderBy(f => f).ToList();
        if (req["apply"]?.GetValue<bool>() ?? false) return ApplyLabels(req, d, dir, labelsFile, cr, name);

        var scored = new List<(string File, double Score)>();
        foreach (var f in files)
        {
            using var b = new Bitmap(f);
            using var c = b.Clone(cr, PixelFormat.Format32bppArgb);
            double s; lock (DetLock) s = Score(d, c);
            scored.Add((Path.GetFileName(f), Math.Round(s, 4)));
        }
        if (scored.Count == 0) throw new AgentError("RECORDING_NOT_FOUND", $"recording '{name}' has no frames yet", "wait for it to finish (events: recording-done)");
        var sorted = scored.OrderByDescending(x => x.Score).ToList();
        var labels = new JsonArray();
        for (int i = 0; i < sorted.Count; i++)
            labels.Add(new JsonObject { ["rank"] = i + 1, ["file"] = sorted[i].File, ["score"] = sorted[i].Score, ["label"] = null });
        File.WriteAllText(labelsFile, labels.ToJsonString(JsonOpts));
        // contact sheet: the highest-scoring frames (positives and the hard negatives among them) first
        int n = Math.Min(48, sorted.Count);
        string sheet = Path.Combine(dir, $"sheet-{detId}.jpg");
        ContactSheet(dir, sorted.Take(n).Select((x, i) => (i + 1, x.File, x.Score)).ToList(), cr, sheet);
        // largest gap in the sorted scores: where a threshold would most naturally go
        double gap = 0, gapAt = double.NaN;
        for (int i = 0; i + 1 < sorted.Count; i++)
            if (sorted[i].Score - sorted[i + 1].Score > gap) { gap = sorted[i].Score - sorted[i + 1].Score; gapAt = (sorted[i].Score + sorted[i + 1].Score) / 2; }
        int above = double.IsNaN(gapAt) ? 0 : sorted.Count(x => x.Score > gapAt);
        return new JsonObject
        {
            ["frames"] = sorted.Count, ["sheet"] = sheet, ["labels"] = labelsFile,
            ["top"] = new JsonArray(sorted.Take(8).Select(x => (JsonNode)x.Score).ToArray()),
            ["median"] = sorted[sorted.Count / 2].Score,
            ["largestGap"] = new JsonObject { ["between"] = double.IsNaN(gapAt) ? null : Math.Round(gapAt, 4), ["size"] = Math.Round(gap, 4), ["framesAbove"] = above },
            ["next"] = $"open the sheet (ranks #1..#{n}, highest scores first); then: detector label {name} --det {detId} --apply --pos <ranks e.g. 1-5,8> --neg <ranks e.g. 6,7,9-30>",
            ["hint"] = above == 0 || above > sorted.Count / 2
                ? "no clear group of high scores: the thing may be rare or absent in this recording (record longer, or while doing the task)"
                : $"{above} frame(s) score above the largest gap: check whether they all really show the thing; the ones that do not are your hard negatives",
        };
    }

    private static List<int> Ranks(string? spec)
    {
        var list = new List<int>();
        if (string.IsNullOrWhiteSpace(spec)) return list;
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var ab = part.Split('-');
            int a = int.Parse(ab[0]), b = ab.Length > 1 ? int.Parse(ab[1]) : a;
            for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++) list.Add(i);
        }
        return list;
    }

    private static JsonNode ApplyLabels(JsonObject req, Detector d, string dir, string labelsFile, Rectangle cr, string recName)
    {
        if (!File.Exists(labelsFile)) throw new AgentError("BAD_ARGUMENT", "no labels yet for this detector", $"detector label {recName} --det {d.Id}");
        var labels = JsonNode.Parse(File.ReadAllText(labelsFile)) as JsonArray ?? new JsonArray();
        var pos = Ranks(req["pos"]?.GetValue<string>()); var neg = Ranks(req["neg"]?.GetValue<string>());
        if (pos.Intersect(neg).Any()) throw new AgentError("BAD_ARGUMENT", "a rank is in both --pos and --neg: " + string.Join(",", pos.Intersect(neg)));
        foreach (var l in labels.OfType<JsonObject>())
        {
            int rank = l["rank"]!.GetValue<int>();
            if (pos.Contains(rank)) l["label"] = "pos"; else if (neg.Contains(rank)) l["label"] = "neg";
        }
        File.WriteAllText(labelsFile, labels.ToJsonString(JsonOpts));
        int np = 0, nn = 0;
        foreach (var l in labels.OfType<JsonObject>())
        {
            string? lab = l["label"]?.GetValue<string>();
            if (lab is not ("pos" or "neg")) continue;
            string f = Path.Combine(dir, l["file"]!.GetValue<string>());
            using var b = new Bitmap(f);
            using var c = b.Clone(cr, PixelFormat.Format32bppArgb);
            string outDir = Path.Combine(FolderOf(d.Id), lab);
            Directory.CreateDirectory(outDir);
            string outFile = Path.Combine(outDir, $"{lab}-rec-{recName}-{Path.GetFileNameWithoutExtension(f)}.png");
            if (File.Exists(outFile)) continue;
            c.Save(outFile, ImageFormat.Png);
            IndexSample(d.Id, outFile, lab, "record:" + recName, l["score"]?.GetValue<double>() ?? 0);
            if (lab == "pos") np++; else nn++;
        }
        return new JsonObject
        {
            ["added"] = new JsonObject { ["pos"] = np, ["neg"] = nn },
            ["have"] = $"{CountSamples(d.Id, "pos")} pos / {CountSamples(d.Id, "neg")} neg",
            ["next"] = $"detector calibrate {d.Id}",
        };
    }

    private static void ContactSheet(string dir, List<(int Rank, string File, double Score)> items, Rectangle cr, string outPath)
    {
        int tw = Math.Min(200, cr.Width), th = Math.Max(1, cr.Height * tw / cr.Width);
        int cols = 6, rows = (items.Count + cols - 1) / cols, cellH = th + 18;
        using var sheet = new Bitmap(cols * (tw + 4), Math.Max(1, rows) * (cellH + 4));
        using var g = Graphics.FromImage(sheet);
        g.Clear(Color.FromArgb(20, 20, 24));
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        using var font = new Font("Segoe UI", 9f, GraphicsUnit.Pixel);
        for (int i = 0; i < items.Count; i++)
        {
            int x = i % cols * (tw + 4) + 2, y = i / cols * (cellH + 4) + 2;
            using (var b = new Bitmap(Path.Combine(dir, items[i].File)))
            using (var c = b.Clone(cr, PixelFormat.Format32bppArgb))
                g.DrawImage(c, new Rectangle(x, y, tw, th));
            g.DrawString($"#{items[i].Rank}  {items[i].Score:0.###}  {items[i].File}", font, Brushes.Gainsboro, x, y + th + 2);
        }
        var enc = ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/jpeg");
        using var ps = new EncoderParameters(1);
        ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 88L);
        sheet.Save(outPath, enc, ps);
    }

    // ================================================================ review (shadow trial)
    public static JsonNode Review(JsonObject req)
    {
        string id = req["id"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector review needs an id");
        int minReal = Math.Clamp(req["minReal"]?.GetValue<int>() ?? 2, 1, 50);
        lock (DetLock)
        {
            var d = Get(id);
            if (d.Shadow.Count == 0)
                throw new AgentError("NOTHING_TO_REVIEW", $"detector '{id}' has no shadow fires", $"watch '[{{\"det\":\"{id}\",\"shadow\":true}}]' --add, then do the task", new JsonObject { ["state"] = StateOf(d, false).State });
            var marks = new Dictionary<long, bool>();
            if (req["mark"]?.GetValue<string>() is string spec)
                foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = part.Split('=');
                    if (kv[0] == "all") continue;   // --mark all=real is the same as --all real
                    if (kv.Length != 2 || !long.TryParse(kv[0], out long seq) || kv[1] is not ("real" or "false"))
                        throw new AgentError("BAD_ARGUMENT", $"--mark '{part}': use seq=real or seq=false", $"detector review {id} --mark 12=real,15=false");
                    marks[seq] = kv[1] == "real";
                }
            if (marks.Count == 0 && req["mark"]?.GetValue<string>() is string ms0 && ms0.StartsWith("all=")) req["all"] = ms0[4..];
            if (req["all"]?.GetValue<string>() is string all)
            {
                if (all is not ("real" or "false")) throw new AgentError("BAD_ARGUMENT", "--all real|false");
                foreach (var s in d.Shadow.Where(s => s.Real == null)) marks[s.Seq] = all == "real";
            }
            int added = 0;
            foreach (var s in d.Shadow)
            {
                if (!marks.TryGetValue(s.Seq, out bool real) || s.Real == real) continue;
                s.Real = real;
                if (s.Crop != null && File.Exists(s.Crop))
                {   // the reviewed fire becomes a sample: a false fire is the hardest negative there is
                    string lab = real ? "pos" : "neg";
                    string outDir = Path.Combine(FolderOf(id), lab);
                    Directory.CreateDirectory(outDir);
                    string outFile = Path.Combine(outDir, $"{lab}-shadow-{s.Seq:D5}.png");
                    if (!File.Exists(outFile))
                    {
                        File.Copy(s.Crop, outFile);
                        IndexSample(id, outFile, lab, "shadow", s.Score);
                        added++;
                    }
                }
            }
            var (labelled, realN, falseN) = ShadowCounts(d);
            int unl = d.Shadow.Count - labelled;
            string verdict;
            if (falseN > 0) { d.Armed = false; verdict = $"{falseN} false fire(s): not armed. They were added as negative samples."; }
            else if (unl == 0 && realN >= minReal) { d.Armed = true; d.ArmedBy = $"shadow trial: {realN} real fire(s), 0 false"; verdict = "armed: every shadow fire was real"; }
            else verdict = unl > 0 ? $"{unl} fire(s) still to review" : $"{realN} real fire(s) so far; {minReal} needed (keep the shadow watch running, or --min-real {realN})";
            SaveDets();
            var fires = new JsonArray(d.Shadow.Select(s => (JsonNode)new JsonObject
            {
                ["seq"] = s.Seq, ["at"] = s.At, ["score"] = s.Score, ["frame"] = s.Frame, ["crop"] = s.Crop,
                ["verdict"] = s.Real == null ? "?" : s.Real == true ? "real" : "false",
            }).ToArray());
            var st = StateOf(d, false);
            string next = falseN > 0 ? $"detector calibrate {id}   (with the new negatives; then a new shadow trial)"
                        : unl > 0 ? $"look at each frame (it shows 0 s after the fire; -1 and -2 show 0.5 and 1.5 s later), then: detector review {id} --mark <seq>=real|false,...   (or --all real / --all false when every fire is the same)"
                        : d.Armed ? $"watch '[{{\"det\":\"{id}\",\"then\":[\"<key>\"],\"settleMs\":250,\"expect\":{{\"det\":\"<success detector>\",\"withinMs\":2000}}}}]'"
                        : "keep the shadow watch running and repeat the task, then review again";
            return new JsonObject
            {
                ["id"] = id, ["state"] = d.Armed ? "armed" : st.State, ["verdict"] = verdict, ["sampledFromReview"] = added,
                ["fires"] = fires, ["meaning"] = d.Meaning, ["notMeaning"] = d.NotMeaning, ["next"] = next,
                ["askYourself"] = "for each frame: did the meaning really hold at that moment? (" + (d.Meaning ?? "") + ")",
            };
        }
    }

    // ================================================================ report (HTML for humans)
    public static JsonNode Report()
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Detector registry</title><style>")
          .Append("body{font-family:Segoe UI,system-ui,sans-serif;background:#f6f6f4;color:#222;margin:24px}")
          .Append(".card{background:#fff;border:1px solid #ddd;border-radius:8px;padding:14px 18px;margin:0 0 16px;max-width:980px}")
          .Append("h1{font-size:20px}h2{font-size:16px;margin:0 0 6px}.st{display:inline-block;padding:1px 8px;border-radius:10px;font-size:12px;color:#fff}")
          .Append(".armed{background:#1c7c3a}.calibrated,.shadow{background:#9a6b00}.sampled,.draft{background:#666}.stale{background:#a12}")
          .Append("table{border-collapse:collapse;font-size:13px}td{padding:2px 10px 2px 0;vertical-align:top}")
          .Append(".imgs img{image-rendering:pixelated;border:1px solid #ccc;margin:2px;max-height:60px}.w{color:#a12;font-size:13px}")
          .Append("</style></head><body><h1>Detector registry</h1>");
        int n = 0;
        lock (DetLock)
        {
            sb.Append($"<p>{Dets.Count} detector(s), generated {DateTime.Now:yyyy-MM-dd HH:mm} by desktop-agent {Program.Version}. Folder: {Esc(DetDir)}</p>");
            foreach (var d in Dets.Values.OrderBy(x => x.Id))
            {
                n++;
                var c = Card(d, true);
                string state = c["state"]!.GetValue<string>();
                sb.Append($"<div class=\"card\"><h2>{Esc(d.Id)} <span class=\"st {state}\">{state}</span></h2><table>");
                void Row(string k, string? v) { if (!string.IsNullOrEmpty(v)) sb.Append($"<tr><td><b>{k}</b></td><td>{Esc(v)}</td></tr>"); }
                Row("means", d.Meaning); Row("does not mean", d.NotMeaning); Row("why", c["why"]?.ToString()); Row("next", c["next"]?.ToString());
                Row("kind", d.Kind + (d.KeyColor != null ? " keyed on " + d.KeyColor : "") + (d.Color != null ? " color " + d.Color : ""));
                Row("anchor", c["anchor"]?.ToString()); Row("rect", string.Join(",", d.Rect));
                Row("threshold / margin", $"{d.Threshold} / {c["margin"]}  (held-out separated: {c["heldOut"]})");
                if (c["shadow"] != null) Row("shadow trial", c["shadow"]!.ToJsonString());
                if (c["outcomes"] != null) Row("outcomes", c["outcomes"]!.ToJsonString());
                sb.Append("</table>");
                if (c["warnings"] is JsonArray ws)
                    foreach (var w in ws) sb.Append($"<div class=\"w\">⚠ {Esc(w?["code"]?.ToString())}: {Esc(w?["message"]?.ToString())}</div>");
                sb.Append("<div class=\"imgs\">");
                if (d.Template != null) sb.Append("template ").Append(Img(Path.Combine(FolderOf(d.Id), d.Template)));
                foreach (var lab in new[] { "pos", "neg" })
                {
                    string dir = Path.Combine(FolderOf(d.Id), lab);
                    if (!Directory.Exists(dir)) continue;
                    sb.Append($"<br>{lab} ");
                    foreach (var f in Directory.GetFiles(dir, "*.png").OrderByDescending(f => f).Take(6)) sb.Append(Img(f));
                }
                sb.Append("</div></div>");
            }
        }
        sb.Append("</body></html>");
        Directory.CreateDirectory(Server.ShotsDir);
        string path = Path.Combine(Server.ShotsDir, "detectors-report.html");
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        return new JsonObject { ["report"] = path, ["detectors"] = n, ["note"] = "self-contained (images inline); nothing is served or uploaded" };
    }

    private static string Esc(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
    private static string Img(string f)
    {
        try { return $"<img title=\"{Esc(Path.GetFileName(f))}\" src=\"data:image/png;base64,{Convert.ToBase64String(File.ReadAllBytes(f))}\">"; }
        catch { return ""; }
    }

    // ================================================================ export / import
    public static JsonNode Export(JsonObject req)
    {
        string id = req["id"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector export needs an id");
        string outPath = req["out"]?.GetValue<string>() ?? Path.Combine(Server.ShotsDir, $"detector-{id}.zip");
        Detector d;
        string defJson;
        lock (DetLock) { d = Get(id); defJson = JsonSerializer.Serialize(d, JsonOpts); }
        var def = JsonNode.Parse(defJson)!.AsObject();
        foreach (var k in new[] { "Fire", "Threshold", "Armed", "ArmedBy", "Shadow", "Fires", "Confirmed", "Unconfirmed", "LastFire" }) def.Remove(k);
        def["ExportedFrom"] = new JsonObject
        {
            ["at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"), ["agent"] = Program.Version,
            ["fingerprint"] = d.Fingerprint?.DeepClone(), ["calibration"] = d.Calibration?.DeepClone(),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        string tmp = outPath + ".tmp";
        int files = 0;
        using (var zs = new FileStream(tmp, FileMode.Create))
        using (var zip = new ZipArchive(zs, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("detector.json");
            using (var w = new StreamWriter(e.Open())) w.Write(def.ToJsonString(JsonOpts));
            string folder = FolderOf(id);
            foreach (var f in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(folder, f).Replace('\\', '/');
                if (rel.StartsWith("pos/") || rel.StartsWith("neg/") || rel is "template.png" or "lookalike.png" or "samples.jsonl")
                { zip.CreateEntryFromFile(f, rel); files++; }
            }
        }
        File.Move(tmp, outPath, true);
        return new JsonObject
        {
            ["exported"] = id, ["out"] = outPath, ["files"] = files,
            ["note"] = "rights do not travel: on the other PC it arrives 'sampled' and must calibrate and pass a shadow trial there",
            ["next"] = $"on the other PC: detector import {Path.GetFileName(outPath)}",
        };
    }

    public static JsonNode Import(JsonObject req)
    {
        string file = req["file"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector import needs a zip file");
        using var zip = ZipFile.OpenRead(file);
        var de = zip.GetEntry("detector.json") ?? throw new AgentError("BAD_ARGUMENT", "not a detector export (no detector.json)");
        JsonObject def;
        using (var r = new StreamReader(de.Open())) def = JsonNode.Parse(r.ReadToEnd())!.AsObject();
        var from = def["ExportedFrom"]?.DeepClone();
        def.Remove("ExportedFrom");
        var d = JsonSerializer.Deserialize<Detector>(def.ToJsonString(), JsonOpts) ?? throw new AgentError("BAD_ARGUMENT", "unreadable detector.json");
        string id = req["as"]?.GetValue<string>() ?? d.Id;
        CheckId(id);
        bool replace = req["replace"]?.GetValue<bool>() ?? false;
        lock (DetLock)
        {
            if (Dets.ContainsKey(id) && !replace)
                throw new AgentError("IMPORT_CONFLICT", $"detector '{id}' exists already", $"detector import {Path.GetFileName(file)} --as {id}2   (or --replace)", new JsonObject { ["id"] = id });
            d.Id = id; d.Schema = 2;
            d.Fire = false; d.Threshold = null; d.Armed = false; d.ArmedBy = null; d.Shadow = new();
            d.Fires = d.Confirmed = d.Unconfirmed = 0; d.LastFire = null; d.Fingerprint = null;
            d.Calibration = new JsonObject { ["reason"] = "imported: calibrate on this PC (rights never travel)", ["importedFrom"] = from };
            string folder = FolderOf(id);
            Directory.CreateDirectory(folder);
            int files = 0;
            foreach (var e in zip.Entries)
            {
                if (e.FullName == "detector.json" || e.FullName.EndsWith("/")) continue;
                string dest = Path.GetFullPath(Path.Combine(folder, e.FullName));
                if (!dest.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar)) continue;   // no path escapes
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                e.ExtractToFile(dest, overwrite: true);
                files++;
            }
            Dets[id] = d;
            SaveDets();
            var card = Card(d, false);
            card["imported"] = files;
            card["note"] = "samples from the other PC are kept (marked in samples.jsonl by their environment); add live samples here too";
            card["next"] = $"detector sample {id} pos and neg here (a few each), then: detector calibrate {id}";
            return card;
        }
    }
}
