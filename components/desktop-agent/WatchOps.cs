using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>
/// v1.6 reflexes: server-side watches that react to the screen in milliseconds while the model is still thinking.
///
/// Born from a real-time control prototype (2026-12, a game EVA task driven by a resident model loop): a model's
/// decide-act cycle takes 1-3 s, so a prompt that is on screen for half a second is missed unless the server watches
/// for it. Three pieces:
///
/// - Detectors: named screen tests that return a score (template = normalized cross-correlation, color = fraction of
///   matching pixels). A detector gets FIRE RIGHTS only by calibration on samples captured through the same live path
///   it will run on: the lowest positive score must beat the highest negative score by a margin. A detector without
///   fire rights may be probed or used in a notify-only watch, but never presses a key.
/// - Plans: asynchronous timed key schedules (the model's "chunk" of input). A newer plan or a firing watch supersedes
///   the running one; keys it holds are always released.
/// - Watches: "when detector D fires, run these keys". By default a firing watch first releases every held key and
///   cancels the running plan, then waits settleMs before its own keys (field result: pressing while still moving
///   boarded 12 of 23 times, settling 250 ms first 8 of 10). Every fire is an event; frames can be saved for analysis.
/// </summary>
internal static class WatchOps
{
    // ================================================================ detectors
    internal sealed class Detector
    {
        public string Id = "";
        public string Kind = "template";            // template | color
        public int[] Rect = new int[4];             // screen x,y,w,h
        public string? Template;                    // file name in the detector folder (template kind)
        public string? Lookalike;                   // optional: score = match(template) - match(lookalike)
        public string? KeyColor;                    // optional "#RRGGBB": match on closeness to this color instead of gray
        public int KeyTol = 80;
        public string? Color;                       // color kind
        public int Tol = 24;
        public double? Threshold;                   // set by calibration
        public bool Fire;                           // set by calibration only
        public JsonObject? Calibration;
        [System.Text.Json.Serialization.JsonIgnore] public float[]? TplCache, LookCache;
        [System.Text.Json.Serialization.JsonIgnore] public int TplW, TplH, LookW, LookH;
    }

    private static readonly object DetLock = new();
    private static Dictionary<string, Detector>? _dets;
    public static string DetDir => Path.Combine(Server.BaseDir, "detectors");
    private static string DetFile => Path.Combine(DetDir, "detectors.json");
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, IncludeFields = true };

    private static Dictionary<string, Detector> Dets
    {
        get
        {
            if (_dets != null) return _dets;
            _dets = new(StringComparer.Ordinal);
            try
            {
                if (File.Exists(DetFile))
                    foreach (var d in JsonSerializer.Deserialize<List<Detector>>(File.ReadAllText(DetFile), JsonOpts) ?? new())
                        _dets[d.Id] = d;
            }
            catch (Exception ex) { Server.Log("detectors-load", DetFile, false, ex.Message); }
            return _dets;
        }
    }

    private static void SaveDets()
    {
        Directory.CreateDirectory(DetDir);
        string tmp = DetFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Dets.Values.OrderBy(d => d.Id).ToList(), JsonOpts));
        File.Move(tmp, DetFile, true);
    }

    private static string FolderOf(string id) => Path.Combine(DetDir, id);

    private static Detector Get(string id) =>
        Dets.TryGetValue(id, out var d) ? d
        : throw new AgentError("DETECTOR_NOT_FOUND", $"no detector '{id}'", "list them with: detector list", new JsonObject { ["id"] = id });

    private static void CheckId(string id)
    {
        if (id.Length is 0 or > 40 || !id.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
            throw new InvalidOperationException("detector id: 1-40 letters, digits, '_' or '-'");
    }

    public static JsonNode DetectorJson(Detector d) => new JsonObject
    {
        ["id"] = d.Id, ["kind"] = d.Kind, ["rect"] = new JsonArray(d.Rect.Select(v => (JsonNode)v).ToArray()),
        ["keyColor"] = d.KeyColor, ["lookalike"] = d.Lookalike != null, ["color"] = d.Color,
        ["threshold"] = d.Threshold, ["fire"] = d.Fire,
        ["samples"] = new JsonObject { ["pos"] = CountSamples(d.Id, "pos"), ["neg"] = CountSamples(d.Id, "neg") },
        ["calibration"] = d.Calibration?.DeepClone(),
    };

    private static int CountSamples(string id, string label)
    {
        string dir = Path.Combine(FolderOf(id), label);
        return Directory.Exists(dir) ? Directory.GetFiles(dir).Length : 0;
    }

    /// <summary>detector-add: define (or redefine) a detector. Any change drops fire rights until it is recalibrated.</summary>
    public static JsonNode Add(JsonObject req)
    {
        string id = req["id"]?.GetValue<string>() ?? throw new InvalidOperationException("detector add needs 'id'");
        CheckId(id);
        string kind = req["kind"]?.GetValue<string>() ?? "template";
        if (kind is not ("template" or "color")) throw new InvalidOperationException("kind must be template or color");
        int[] rect = IntArr(req["rect"], 4) ?? throw new InvalidOperationException("detector add needs 'rect' [x,y,w,h]");
        if (rect[2] <= 0 || rect[3] <= 0 || rect[2] * rect[3] > 1920 * 1080)
            throw new InvalidOperationException("rect w,h must be positive and the area at most 1920x1080");
        var d = new Detector { Id = id, Kind = kind, Rect = rect };
        string folder = FolderOf(id);
        Directory.CreateDirectory(folder);
        if (kind == "template")
        {
            d.KeyColor = req["keyColor"]?.GetValue<string>();
            if (d.KeyColor != null) DesktopOps.ParseHex(d.KeyColor);
            d.KeyTol = Math.Clamp(req["keyTol"]?.GetValue<int>() ?? 80, 8, 255);
            d.Template = SaveImageParam(req, "template", folder, "template.png")
                         ?? throw new InvalidOperationException("template kind needs 'templateRect' [x,y,w,h] (captured now) or 'templateBase64'");
            d.Lookalike = SaveImageParam(req, "lookalike", folder, "lookalike.png");
            using (var t = new Bitmap(Path.Combine(folder, d.Template)))
                if (t.Width > rect[2] || t.Height > rect[3])
                    throw new InvalidOperationException($"template {t.Width}x{t.Height} is larger than the detector rect {rect[2]}x{rect[3]}");
        }
        else
        {
            d.Color = req["color"]?.GetValue<string>() ?? throw new InvalidOperationException("color kind needs 'color' #RRGGBB");
            DesktopOps.ParseHex(d.Color);
            d.Tol = Math.Clamp(req["tol"]?.GetValue<int>() ?? 24, 0, 255);
        }
        lock (DetLock)
        {
            bool existed = Dets.ContainsKey(id);
            Dets[id] = d;
            SaveDets();
            return new JsonObject
            {
                ["detector"] = DetectorJson(d), ["replaced"] = existed,
                ["next"] = "add samples (detector sample <id> pos|neg, at least 3 each, captured live), then: detector calibrate <id>",
            };
        }
    }

    private static string? SaveImageParam(JsonObject req, string name, string folder, string file)
    {
        string path = Path.Combine(folder, file);
        if (req[name + "Base64"]?.GetValue<string>() is string b64)
        {
            using var ms = new MemoryStream(Convert.FromBase64String(b64));
            using var tmp = new Bitmap(ms);
            using var copy = new Bitmap(tmp);
            copy.Save(path, ImageFormat.Png);
            return file;
        }
        if (IntArr(req[name + "Rect"], 4) is int[] r)
        {
            using var bmp = DesktopOps.CaptureBitmap(r[0], r[1], r[2], r[3]);
            bmp.Save(path, ImageFormat.Png);
            return file;
        }
        return null;
    }

    public static JsonNode Remove(string id)
    {
        lock (DetLock)
        {
            Get(id);
            Dets.Remove(id);
            SaveDets();
        }
        lock (WatchLock) _watches.RemoveAll(w => w.Det == id);
        return new JsonObject { ["removed"] = id, ["note"] = $"samples and templates stay in {FolderOf(id)}" };
    }

    public static JsonNode List()
    {
        lock (DetLock)
            return new JsonObject { ["detectors"] = new JsonArray(Dets.Values.OrderBy(d => d.Id).Select(DetectorJson).ToArray()), ["dir"] = DetDir };
    }

    /// <summary>detector-sample: store a labelled sample. Default = capture the detector rect from the live screen now,
    /// which is the same path the watcher uses (the calibration lesson). A file may be given instead.</summary>
    public static JsonNode Sample(JsonObject req)
    {
        string id = req["id"]?.GetValue<string>() ?? throw new InvalidOperationException("detector sample needs 'id'");
        string label = req["label"]?.GetValue<string>() ?? throw new InvalidOperationException("label must be pos or neg");
        if (label is not ("pos" or "neg")) throw new InvalidOperationException("label must be pos or neg");
        Detector d;
        lock (DetLock) d = Get(id);
        string dir = Path.Combine(FolderOf(id), label);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"{label}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        string? warning = null;
        Bitmap crop;
        if (req["file"]?.GetValue<string>() is string file)
        {
            using var src = new Bitmap(file);
            if (file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                warning = "JPEG sample: lossy compression shifts template scores (by up to 0.15 in the field). The watcher scores raw frames, so prefer live samples (omit --file) or PNG.";
            int ox, oy;
            if (IntArr(req["origin"], 2) is int[] o) { ox = o[0]; oy = o[1]; }
            else if (src.Width == d.Rect[2] && src.Height == d.Rect[3]) { ox = d.Rect[0]; oy = d.Rect[1]; }
            else { var vs = DesktopOps.VirtualScreenRect(); ox = vs.x; oy = vs.y; }
            var cr = new Rectangle(d.Rect[0] - ox, d.Rect[1] - oy, d.Rect[2], d.Rect[3]);
            if (cr.X < 0 || cr.Y < 0 || cr.Right > src.Width || cr.Bottom > src.Height)
                throw new InvalidOperationException($"the detector rect is not inside the image (image {src.Width}x{src.Height} at screen {ox},{oy}); pass --origin x,y = the screen position of the image's top-left");
            crop = src.Clone(cr, PixelFormat.Format32bppArgb);
        }
        else crop = DesktopOps.CaptureBitmap(d.Rect[0], d.Rect[1], d.Rect[2], d.Rect[3]);
        using (crop)
        {
            crop.Save(path, ImageFormat.Png);
            double score = Score(d, crop);
            var res = new JsonObject { ["id"] = id, ["label"] = label, ["path"] = path, ["score"] = Math.Round(score, 4), ["count"] = CountSamples(id, label) };
            if (warning != null) res["warning"] = warning;
            return res;
        }
    }

    /// <summary>detector-calibrate: score every sample; grant fire rights only if positives and negatives separate
    /// with at least minMargin (and there are at least minSamples of each). The threshold is the midpoint.</summary>
    public static JsonNode Calibrate(JsonObject req)
    {
        string id = req["id"]?.GetValue<string>() ?? throw new InvalidOperationException("detector calibrate needs 'id'");
        double minMargin = req["minMargin"]?.GetValue<double>() ?? 0.05;
        int minSamples = Math.Max(1, req["minSamples"]?.GetValue<int>() ?? 3);
        lock (DetLock)
        {
            var d = Get(id);
            d.TplCache = d.LookCache = null;
            List<double> Scores(string label)
            {
                var list = new List<double>();
                string dir = Path.Combine(FolderOf(id), label);
                if (!Directory.Exists(dir)) return list;
                foreach (var f in Directory.GetFiles(dir).OrderBy(f => f))
                {
                    using var b = new Bitmap(f);
                    if (b.Width != d.Rect[2] || b.Height != d.Rect[3]) continue;   // from an older rect
                    list.Add(Math.Round(Score(d, b), 4));
                }
                return list;
            }
            var pos = Scores("pos"); var neg = Scores("neg");
            string? why = null;
            double minPos = pos.Count > 0 ? pos.Min() : double.NaN, maxNeg = neg.Count > 0 ? neg.Max() : double.NaN;
            double margin = minPos - maxNeg;
            if (pos.Count < minSamples || neg.Count < minSamples) why = $"need at least {minSamples} positive and {minSamples} negative samples of the current rect (have {pos.Count} / {neg.Count})";
            else if (!(margin >= minMargin)) why = $"positives and negatives overlap or are too close: lowest positive {minPos:0.####}, highest negative {maxNeg:0.####}, margin {margin:0.####} < {minMargin}";
            d.Fire = why == null;
            d.Threshold = d.Fire ? Math.Round((minPos + maxNeg) / 2, 4) : null;
            d.Calibration = new JsonObject
            {
                ["at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                ["nPos"] = pos.Count, ["nNeg"] = neg.Count,   // the closest calls are what matter: lowest positives, highest negatives
                ["posLowest"] = new JsonArray(pos.OrderBy(v => v).Take(5).Select(v => (JsonNode)v).ToArray()),
                ["negHighest"] = new JsonArray(neg.OrderByDescending(v => v).Take(5).Select(v => (JsonNode)v).ToArray()),
                ["minPos"] = double.IsNaN(minPos) ? null : minPos, ["maxNeg"] = double.IsNaN(maxNeg) ? null : maxNeg,
                ["margin"] = double.IsNaN(margin) ? null : Math.Round(margin, 4), ["minMargin"] = minMargin,
                ["fire"] = d.Fire, ["reason"] = why,
            };
            SaveDets();
            if (!d.Fire) lock (WatchLock) _watches.RemoveAll(w => w.Det == id && w.Acts);
            return DetectorJson(d);
        }
    }

    public static JsonNode Probe(JsonObject req)
    {
        var ids = req["ids"] is JsonArray a ? a.Select(v => v!.GetValue<string>()).ToList() : null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = new JsonObject();
        List<Detector> list;
        lock (DetLock) list = ids == null ? Dets.Values.ToList() : ids.Select(Get).ToList();
        foreach (var d in list)
        {
            using var b = DesktopOps.CaptureBitmap(d.Rect[0], d.Rect[1], d.Rect[2], d.Rect[3]);
            double s = Score(d, b);
            res[d.Id] = new JsonObject { ["score"] = Math.Round(s, 4), ["threshold"] = d.Threshold, ["fire"] = d.Fire, ["over"] = d.Threshold is double t && s >= t };
        }
        return new JsonObject { ["scores"] = res, ["ms"] = sw.ElapsedMilliseconds };
    }

    // ---------------------------------------------------------------- scoring
    public static double Score(Detector d, Bitmap img)
    {
        var (buf, stride) = Bytes(img);
        int w = img.Width, h = img.Height;
        if (d.Kind == "color")
        {
            var c = DesktopOps.ParseHex(d.Color!);
            long hit = 0;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * stride + x * 4;
                    if (Math.Abs(buf[i] - c.B) <= d.Tol && Math.Abs(buf[i + 1] - c.G) <= d.Tol && Math.Abs(buf[i + 2] - c.R) <= d.Tol) hit++;
                }
            return hit / ((double)w * h);
        }
        if (d.TplCache == null)
        {
            using (var t = new Bitmap(Path.Combine(FolderOf(d.Id), d.Template!))) { d.TplCache = Channel(d, t); d.TplW = t.Width; d.TplH = t.Height; }
            if (d.Lookalike != null)
                using (var l = new Bitmap(Path.Combine(FolderOf(d.Id), d.Lookalike))) { d.LookCache = Channel(d, l); d.LookW = l.Width; d.LookH = l.Height; }
        }
        var img2 = Channel(d, buf, stride, w, h);
        double s = Ncc.Max(img2, w, h, d.TplCache, d.TplW, d.TplH);
        if (d.LookCache != null && d.LookW <= w && d.LookH <= h) s -= Ncc.Max(img2, w, h, d.LookCache, d.LookW, d.LookH);
        return s;
    }

    private static (byte[] buf, int stride) Bytes(Bitmap b)
    {
        var data = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var buf = new byte[data.Stride * b.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            return (buf, data.Stride);
        }
        finally { b.UnlockBits(data); }
    }

    private static float[] Channel(Detector d, Bitmap b) { var (buf, stride) = Bytes(b); return Channel(d, buf, stride, b.Width, b.Height); }

    /// <summary>Gray, or with keyColor: closeness to that color (0 = farther than keyTol, 255 = exact). Keying on the
    /// text color makes a prompt match on any background (the field case: yellow prompt text over terrain).</summary>
    private static float[] Channel(Detector d, byte[] buf, int stride, int w, int h)
    {
        var o = new float[w * h];
        (int R, int G, int B)? key = d.KeyColor != null ? DesktopOps.ParseHex(d.KeyColor) : null;
        float scale = 255f / d.KeyTol;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * stride + x * 4;
                if (key is { } k)
                {
                    int dist = Math.Max(Math.Abs(buf[i] - k.B), Math.Max(Math.Abs(buf[i + 1] - k.G), Math.Abs(buf[i + 2] - k.R)));
                    o[y * w + x] = Math.Max(0, d.KeyTol - dist) * scale;
                }
                else o[y * w + x] = 0.114f * buf[i] + 0.587f * buf[i + 1] + 0.299f * buf[i + 2];
            }
        return o;
    }

    // ================================================================ plans (async timed keys)
    private static readonly object PlanLock = new();
    private static long _planGen;
    private static readonly HashSet<string> Held = new(StringComparer.OrdinalIgnoreCase);
    internal sealed record Step(string Key, int Ms, int At);

    public static List<Step> ParseSteps(JsonNode? node, int maxAt = 10000)
    {
        var list = new List<Step>();
        if (node is not JsonArray arr) return list;
        if (arr.Count > 32) throw new InvalidOperationException("at most 32 steps");
        foreach (var n in arr)
        {
            string key; int ms = 50, at = 0;
            if (n is JsonObject o)
            {
                key = o["key"]?.GetValue<string>() ?? throw new InvalidOperationException("step needs 'key'");
                ms = o["ms"]?.GetValue<int>() ?? 50; at = o["at"]?.GetValue<int>() ?? 0;
            }
            else
            {   // shorthand "key:ms@at"
                string s = n!.GetValue<string>();
                int atIdx = s.LastIndexOf('@');
                string a = atIdx >= 0 ? s[..atIdx] : s;
                if (atIdx >= 0) at = int.Parse(s[(atIdx + 1)..]);
                int c = a.LastIndexOf(':');
                if (c > 0 && int.TryParse(a[(c + 1)..], out int m)) { key = a[..c]; ms = m; }
                else key = a;
            }
            DesktopOps.ResolveKeyToken(key);   // validates the name now, not at press time
            if (ms is < 10 or > 10000 || at < 0 || at > maxAt) throw new InvalidOperationException($"step '{key}': ms 10..10000, at 0..{maxAt}");
            list.Add(new Step(key, ms, at));
        }
        return list;
    }

    /// <summary>Start a plan. cancel=true first supersedes the running plan and releases every held key.
    /// guardHwnd != 0: each key press is skipped (and the plan stops) if that window is no longer in front.</summary>
    public static long StartPlan(List<Step> steps, int delayMs, bool cancel, long guardHwnd, string origin)
    {
        long gen;
        lock (PlanLock)
        {
            if (cancel) ReleaseHeldLocked();
            gen = ++_planGen;
        }
        if (steps.Count == 0) return gen;
        var evs = new List<(double At, string Key, bool Down)>();
        foreach (var s in steps) { evs.Add((delayMs + s.At, s.Key, true)); evs.Add((delayMs + s.At + s.Ms, s.Key, false)); }
        evs.Sort((a, b) => a.At != b.At ? a.At.CompareTo(b.At) : a.Down.CompareTo(b.Down));   // ups before downs at the same time
        var t = new Thread(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool aborted = false;
            foreach (var (at, key, down) in evs)
            {
                double wait = at - sw.Elapsed.TotalMilliseconds;
                if (wait > 0) DesktopOps.PreciseWait(wait);
                lock (PlanLock)
                {
                    if (down)
                    {
                        if (_planGen != gen || aborted) continue;   // superseded: start nothing new
                        if (guardHwnd != 0 && NativeMethods.GetForegroundWindow().ToInt64() != guardHwnd)
                        {
                            aborted = true;
                            AddEvent(new JsonObject { ["type"] = "plan-aborted", ["gen"] = gen, ["origin"] = origin, ["reason"] = "guard window not in front" });
                            continue;
                        }
                        DesktopOps.KeyDown(key); Held.Add(key);
                    }
                    else if (Held.Remove(key)) DesktopOps.KeyUp(key);   // always release what this or an older plan pressed
                }
            }
        }) { IsBackground = true, Name = "plan-" + gen, Priority = ThreadPriority.AboveNormal };
        t.Start();
        return gen;
    }

    private static void ReleaseHeldLocked()
    {
        _planGen++;
        foreach (var k in Held.ToList()) { try { DesktopOps.KeyUp(k); } catch { } }
        Held.Clear();
    }

    public static JsonNode ReleaseAll(bool clearWatches)
    {
        int n;
        lock (PlanLock) { n = Held.Count; ReleaseHeldLocked(); }
        int cleared = 0;
        if (clearWatches) lock (WatchLock) { cleared = _watches.Count; _watches.Clear(); }
        return new JsonObject { ["released"] = n, ["watchesCleared"] = cleared };
    }

    // ================================================================ watches
    internal sealed class Watch
    {
        public string Id = "", Det = "", Owner = "default";
        public List<Step> Then = new();
        public bool Once = true, ReleaseHeld = true, SaveFrames;
        public int RefireMs = 500, SettleMs;
        public DateTime? Expires;
        public string? RequireFg;          // foreground title prefix
        public long RequireHwnd;           // or an exact window
        public int[]? FrameRect;
        public DateTime Last = DateTime.MinValue;
        public bool Acts => Then.Count > 0 || ReleaseHeld;
    }

    private static readonly object WatchLock = new();
    private static readonly List<Watch> _watches = new();
    private static Thread? _watcher;
    private static int _intervalMs = 15;
    private static long _ticks; private static double _tickMsSum, _tickMsMax;
    private static readonly Dictionary<string, double> _lastScores = new();

    /// <summary>watch: replace (or with add=true extend) the armed watches of the server.</summary>
    public static JsonNode SetWatches(JsonObject req, string owner)
    {
        var parsed = new List<Watch>();
        int i = 0;
        foreach (var n in req["watches"] as JsonArray ?? new JsonArray())
        {
            var o = n as JsonObject ?? throw new InvalidOperationException("each watch is an object");
            string det = o["det"]?.GetValue<string>() ?? throw new InvalidOperationException("watch needs 'det'");
            var w = new Watch
            {
                Id = o["id"]?.GetValue<string>() ?? $"w{i}:{det}", Det = det, Owner = owner,
                Then = ParseSteps(o["then"], 3000),
                Once = o["once"]?.GetValue<bool>() ?? true,
                RefireMs = Math.Clamp(o["refireMs"]?.GetValue<int>() ?? 500, 50, 60000),
                SettleMs = Math.Clamp(o["settleMs"]?.GetValue<int>() ?? 0, 0, 3000),
                ReleaseHeld = o["releaseHeld"]?.GetValue<bool>() ?? true,
                SaveFrames = o["saveFrames"]?.GetValue<bool>() ?? false,
                RequireFg = o["requireFg"]?.GetValue<string>(),
                RequireHwnd = o["requireHwnd"]?.GetValue<long>() ?? 0,
                FrameRect = IntArr(o["frameRect"], 4),
            };
            if (o["ttlMs"]?.GetValue<int>() is int ttl && ttl > 0) w.Expires = DateTime.Now.AddMilliseconds(Math.Min(ttl, 3_600_000));
            lock (DetLock)
            {
                var d = Get(det);
                if (w.Acts && !d.Fire)
                    throw new AgentError("DETECTOR_NO_FIRE_RIGHTS",
                        $"detector '{det}' has no fire rights, so a watch on it may not press or release keys",
                        $"calibrate it (detector sample {det} pos|neg, then detector calibrate {det}); or arm a notify-only watch with \"releaseHeld\":false and no \"then\"",
                        new JsonObject { ["det"] = det, ["calibration"] = d.Calibration?.DeepClone() });
                if (d.Threshold == null)
                    throw new AgentError("DETECTOR_UNCALIBRATED", $"detector '{det}' has no threshold yet", $"detector calibrate {det}", new JsonObject { ["det"] = det });
            }
            parsed.Add(w); i++;
        }
        if (req["intervalMs"]?.GetValue<int>() is int iv) _intervalMs = Math.Clamp(iv, 10, 1000);
        lock (WatchLock)
        {
            if (!(req["add"]?.GetValue<bool>() ?? false)) _watches.Clear();
            foreach (var w in parsed) { _watches.RemoveAll(x => x.Id == w.Id); _watches.Add(w); }
            if (_watches.Count > 0 && _watcher == null)
            {
                _watcher = new Thread(WatchLoop) { IsBackground = true, Name = "watcher", Priority = ThreadPriority.AboveNormal };
                _watcher.Start();
            }
            return new JsonObject { ["armed"] = new JsonArray(_watches.Select(w => (JsonNode)w.Id).ToArray()), ["intervalMs"] = _intervalMs };
        }
    }

    public static JsonNode Status()
    {
        lock (WatchLock)
        {
            var now = DateTime.Now;
            return new JsonObject
            {
                ["watches"] = new JsonArray(_watches.Select(w => (JsonNode)new JsonObject
                {
                    ["id"] = w.Id, ["det"] = w.Det, ["owner"] = w.Owner, ["then"] = StepsJson(w.Then), ["settleMs"] = w.SettleMs,
                    ["releaseHeld"] = w.ReleaseHeld, ["once"] = w.Once,
                    ["expiresInMs"] = w.Expires is DateTime e ? (int)(e - now).TotalMilliseconds : null,
                }).ToArray()),
                ["intervalMs"] = _intervalMs, ["ticks"] = _ticks,
                ["tickMsMean"] = _ticks > 0 ? Math.Round(_tickMsSum / _ticks, 2) : null, ["tickMsMax"] = Math.Round(_tickMsMax, 2),
                ["lastScores"] = new JsonObject(_lastScores.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)Math.Round(kv.Value, 4)))),
                ["held"] = new JsonArray(HeldSnapshot().Select(k => (JsonNode)k).ToArray()),
                ["nextEvent"] = NextSeq,
            };
        }
    }

    private static List<string> HeldSnapshot() { lock (PlanLock) return Held.ToList(); }

    private static JsonArray StepsJson(List<Step> s) =>
        new(s.Select(x => (JsonNode)new JsonObject { ["key"] = x.Key, ["ms"] = x.Ms, ["at"] = x.At }).ToArray());

    private static void WatchLoop()
    {
        while (true)
        {
            Thread.Sleep(_intervalMs);
            List<Watch> ws;
            lock (WatchLock) ws = _watches.ToList();
            if (ws.Count == 0) continue;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var now = DateTime.Now;
            var scores = new Dictionary<string, double>();
            try
            {
                foreach (var det in ws.Select(w => w.Det).Distinct())
                {
                    Detector d;
                    lock (DetLock) { if (!Dets.TryGetValue(det, out d!)) continue; }
                    using var b = DesktopOps.CaptureBitmap(d.Rect[0], d.Rect[1], d.Rect[2], d.Rect[3]);
                    scores[det] = Score(d, b);
                }
            }
            catch (Exception ex)
            {
                AddEvent(new JsonObject { ["type"] = "error", ["error"] = ex.Message });
                Thread.Sleep(500);
                continue;
            }
            foreach (var w in ws)
            {
                if (!scores.TryGetValue(w.Det, out double v)) continue;
                double? thr; bool fireRights;
                lock (DetLock) { var d = Dets[w.Det]; thr = d.Threshold; fireRights = d.Fire; }
                if (thr == null || v < thr) continue;
                if (w.Expires is DateTime e && now > e) continue;
                if ((now - w.Last).TotalMilliseconds < w.RefireMs) continue;
                if (w.RequireHwnd != 0 && NativeMethods.GetForegroundWindow().ToInt64() != w.RequireHwnd) continue;
                if (w.RequireFg != null && !DesktopOps.ForegroundInfo().Title.StartsWith(w.RequireFg, StringComparison.Ordinal)) continue;
                w.Last = now;
                var ev = new JsonObject { ["type"] = "fire", ["id"] = w.Id, ["det"] = w.Det, ["score"] = Math.Round(v, 4), ["threshold"] = thr };
                string? blocked = w.Acts ? Blocked(w.Owner, fireRights) : null;
                if (blocked != null) ev["blocked"] = blocked;
                else if (w.Acts)
                {
                    long gen = StartPlan(w.Then, w.SettleMs, w.ReleaseHeld, w.RequireHwnd, "watch:" + w.Id);
                    ev["then"] = StepsJson(w.Then); ev["settleMs"] = w.SettleMs; ev["releasedHeld"] = w.ReleaseHeld; ev["plan"] = gen;
                }
                long seq = AddEvent(ev);
                if (w.SaveFrames) SaveFrames(seq, w);
                Server.Log("watch-fire", $"id={w.Id} det={w.Det} score={v:0.####}", blocked == null, blocked);
                if (w.Once) lock (WatchLock) _watches.Remove(w);
            }
            sw.Stop();
            lock (WatchLock)
            {
                _ticks++; double ms = sw.Elapsed.TotalMilliseconds; _tickMsSum += ms; _tickMsMax = Math.Max(_tickMsMax, ms);
                foreach (var kv in scores) _lastScores[kv.Key] = kv.Value;
            }
        }
    }

    /// <summary>The same gates as direct input, checked at fire time (a watch may outlive the situation it was armed in).</summary>
    private static string? Blocked(string owner, bool fireRights)
    {
        if (!fireRights) return "DETECTOR_NO_FIRE_RIGHTS";
        if (File.Exists(Server.StopPath)) return "AGENT_STOPPED";
        if (Server.LeaseHolderOtherThan(owner) is string holder) return "DESKTOP_LEASED:" + holder;
        if (DesktopOps.GetLockState().locked) return "DESKTOP_LOCKED";
        return null;
    }

    private static void SaveFrames(long seq, Watch w)
    {
        int[] r = w.FrameRect ?? ForegroundRect();
        string dir = Path.Combine(Server.ShotsDir, "fires");
        string safe = new(w.Id.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        var t = new Thread(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var (k, atMs) in new[] { (0, 0), (1, 500), (2, 1500) })
            {
                double wait = atMs - sw.Elapsed.TotalMilliseconds;
                if (wait > 0) Thread.Sleep((int)wait);
                try
                {
                    using var b = DesktopOps.CaptureBitmap(r[0], r[1], r[2], r[3]);
                    var res = ObserveOps.Save(b, new Rectangle(0, 0, r[2], r[3]), dir, $"fire-{seq:D5}-{safe}-{k}", "jpg", 85, 0.5);
                    if (k == 0) AddEvent(new JsonObject { ["type"] = "frames", ["of"] = seq, ["first"] = res.Path, ["dir"] = dir });
                }
                catch (Exception ex) { AddEvent(new JsonObject { ["type"] = "error", ["error"] = "save frames: " + ex.Message }); }
            }
        }) { IsBackground = true };
        t.Start();
    }

    private static int[] ForegroundRect()
    {
        IntPtr h = NativeMethods.GetForegroundWindow();
        if (h != IntPtr.Zero && NativeMethods.GetWindowRect(h, out var rc) && rc.Right > rc.Left && rc.Bottom > rc.Top)
            return new[] { rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top };
        var vs = DesktopOps.VirtualScreenRect();
        return new[] { vs.x, vs.y, vs.w, vs.h };
    }

    // ================================================================ events
    private static readonly object EvLock = new();
    private static readonly List<JsonObject> _events = new();
    private static long _evBase;   // seq of _events[0]
    private const int MaxEvents = 5000;
    private static long NextSeq { get { lock (EvLock) return _evBase + _events.Count; } }

    public static long AddEvent(JsonObject ev)
    {
        lock (EvLock)
        {
            long seq = _evBase + _events.Count;
            ev["seq"] = seq;
            ev["t"] = Math.Round(DateTimeOffset.Now.ToUnixTimeMilliseconds() / 1000.0, 3);
            _events.Add(ev);
            if (_events.Count > MaxEvents) { _events.RemoveRange(0, 1000); _evBase += 1000; }
            return seq;
        }
    }

    public static JsonNode Events(long since)
    {
        lock (EvLock)
        {
            long from = Math.Max(since, _evBase);
            var arr = new JsonArray();
            for (long s = from; s < _evBase + _events.Count; s++) arr.Add(_events[(int)(s - _evBase)].DeepClone());
            return new JsonObject { ["events"] = arr, ["next"] = _evBase + _events.Count, ["dropped"] = since < _evBase ? _evBase - since : 0 };
        }
    }

    // ================================================================ helpers
    private static int[]? IntArr(JsonNode? n, int len)
    {
        if (n is JsonArray a && a.Count == len) return a.Select(v => v!.GetValue<int>()).ToArray();
        if (n is JsonValue v2 && v2.TryGetValue<string>(out var s))
        {
            var p = s.Split(',').Select(int.Parse).ToArray();
            if (p.Length == len) return p;
        }
        return null;
    }
}

/// <summary>Max zero-mean normalized cross-correlation of a template over an image (both single-channel floats).
/// Coarse search on a downsampled pair, then full-resolution refinement around the best few candidates.</summary>
internal static class Ncc
{
    public static double Max(float[] img, int w, int h, float[] tpl, int tw, int th)
    {
        if (tw > w || th > h) return 0;
        int f = Math.Clamp(Math.Min(tw, th) / 8, 1, 4);
        var cands = new List<(double S, int X, int Y)>();
        if (f > 1)
        {
            var (si, sw, sh) = Down(img, w, h, f);
            var (st, stw, sth) = Down(tpl, tw, th, f);
            var prep = Prep(st);
            for (int y = 0; y + sth <= sh; y++)
                for (int x = 0; x + stw <= sw; x++)
                {
                    double s = At(si, sw, x, y, st, stw, sth, prep);
                    if (cands.Count < 3 || s > cands[^1].S)
                    {
                        cands.Add((s, x * f, y * f)); cands.Sort((a, b) => b.S.CompareTo(a.S));
                        if (cands.Count > 3) cands.RemoveAt(3);
                    }
                }
        }
        else cands.Add((0, 0, 0));
        var p = Prep(tpl);
        double best = -1;
        foreach (var (_, cx, cy) in cands)
        {
            int r = f > 1 ? f : int.MaxValue;
            int x0 = f > 1 ? Math.Max(0, cx - r) : 0, x1 = f > 1 ? Math.Min(w - tw, cx + r) : w - tw;
            int y0 = f > 1 ? Math.Max(0, cy - r) : 0, y1 = f > 1 ? Math.Min(h - th, cy + r) : h - th;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    best = Math.Max(best, At(img, w, x, y, tpl, tw, th, p));
        }
        return best;
    }

    private static (float[] Z, double Norm) Prep(float[] t)
    {
        double mean = 0; foreach (var v in t) mean += v; mean /= t.Length;
        var z = new float[t.Length]; double n2 = 0;
        for (int i = 0; i < t.Length; i++) { z[i] = (float)(t[i] - mean); n2 += z[i] * (double)z[i]; }
        return (z, Math.Sqrt(n2));
    }

    private static double At(float[] img, int w, int ox, int oy, float[] _, int tw, int th, (float[] Z, double Norm) p)
    {
        if (p.Norm < 1e-6) return 0;
        double sum = 0, sum2 = 0, cross = 0; int n = tw * th;
        for (int y = 0; y < th; y++)
        {
            int row = (oy + y) * w + ox, trow = y * tw;
            for (int x = 0; x < tw; x++)
            {
                float v = img[row + x];
                sum += v; sum2 += v * (double)v; cross += v * (double)p.Z[trow + x];
            }
        }
        double var = sum2 - sum * sum / n;
        if (var < 1e-6) return 0;      // flat patch (e.g. no keyed color at all): no match
        return cross / (Math.Sqrt(var) * p.Norm);
    }

    private static (float[] A, int W, int H) Down(float[] a, int w, int h, int f)
    {
        int ow = w / f, oh = h / f;
        var o = new float[ow * oh];
        for (int y = 0; y < oh; y++)
            for (int x = 0; x < ow; x++)
            {
                float s = 0;
                for (int dy = 0; dy < f; dy++) for (int dx = 0; dx < f; dx++) s += a[(y * f + dy) * w + x * f + dx];
                o[y * ow + x] = s / (f * f);
            }
        return (o, ow, oh);
    }
}
