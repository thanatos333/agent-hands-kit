using System.Buffers;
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
///
/// v1.7 (AI onboarding, design/ai-onboarding.md section 4): detectors have a lifecycle
/// (draft -> sampled -> calibrated -> shadow -> armed, and stale), a meaning and a not-meaning, an optional window
/// anchor (rect relative to a window's client area) and an environment fingerprint; calibration also checks a
/// held-out part of the samples; watches can run as a shadow trial (notify-only, fires reviewed by the agent) and can
/// declare an expected outcome, which turns every fire into a confirmed or unconfirmed outcome event. Every response
/// of the flow carries `state` and a literal `next` command.
/// </summary>
internal static class WatchOps
{
    // ================================================================ detectors
    internal sealed class ShadowFire
    {
        public long Seq;
        public string At = "";
        public double Score;
        public string? Crop;            // raw PNG of the detector rect at fire time (becomes a sample when reviewed)
        public string? Frame;           // first saved frame (JPG, for looking)
        public bool? Real;              // the reviewer's verdict: true = the meaning really held, false = false fire
    }

    internal sealed class Detector
    {
        public int Schema = 1;                      // 1 = made by 1.6 (absolute rect, no lifecycle); 2 = 1.7
        public string Id = "";
        public string Kind = "template";            // template | color
        public int[] Rect = new int[4];             // x,y,w,h: screen pixels, or client pixels of the anchor window
        public string? Anchor;                      // v1.7: window selector (process name, title substring); null = absolute
        public string? Meaning, NotMeaning;         // v1.7: what a fire means, and what it does not prove
        public string? Recipe;
        public string? Template;                    // file name in the detector folder (template kind)
        public string? Lookalike;                   // optional: score = match(template) - match(lookalike)
        public string? KeyColor;                    // optional "#RRGGBB": match on closeness to this color instead of gray
        public int KeyTol = 80;
        public string? Color;                       // color kind
        public int Tol = 24;
        public double MinMargin = 0.05;
        public double? Threshold;                   // set by calibration
        public bool Fire;                           // calibration passed (rights to act need Armed in schema 2)
        public JsonObject? Calibration;
        public JsonObject? Fingerprint;             // v1.7: environment at calibration
        public bool Armed;                          // v1.7: passed a shadow trial (or armed by a human with --force)
        public string? ArmedBy;
        public List<ShadowFire> Shadow = new();
        public int Fires, Confirmed, Unconfirmed;   // v1.7: outcome counts of acting watches with "expect"
        public string? LastFire;
        [System.Text.Json.Serialization.JsonIgnore] public float[]? TplCache, LookCache;
        [System.Text.Json.Serialization.JsonIgnore] public int TplW, TplH, LookW, LookH;
        [System.Text.Json.Serialization.JsonIgnore] public bool AnchorLost;
        // Set when `detector add` replaces this definition (or `detector remove` drops it). A watch keeps
        // the object it was armed with; input gates follow this link so a redefined detector's rights apply.
        [System.Text.Json.Serialization.JsonIgnore] public volatile Detector? ReplacedBy;
        [System.Text.Json.Serialization.JsonIgnore] public volatile bool Removed;
        /// <summary>The definition that is current now (the end of the replacement chain).</summary>
        internal Detector Current()
        {
            var d = this;
            for (int i = 0; i < 64 && d.ReplacedBy is { } next; i++) d = next;
            return d;
        }
    }

    internal static readonly object DetLock = new();
    private static Dictionary<string, Detector>? _dets;
    public static string DetDir => Path.Combine(Server.BaseDir, "detectors");
    private static string DetFile => Path.Combine(DetDir, "detectors.json");
    internal static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, IncludeFields = true };

    internal static Dictionary<string, Detector> Dets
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

    internal static void SaveDets()
    {
        Directory.CreateDirectory(DetDir);
        string tmp = DetFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Dets.Values.OrderBy(d => d.Id).ToList(), JsonOpts));
        File.Move(tmp, DetFile, true);
    }

    internal static string FolderOf(string id) => Path.Combine(DetDir, id);

    internal static Detector Get(string id) =>
        Dets.TryGetValue(id, out var d) ? d
        : throw new AgentError("DETECTOR_NOT_FOUND", $"no detector '{id}'", "list them with: detector list", new JsonObject { ["id"] = id });

    internal static void CheckId(string id)
    {
        if (id.Length is 0 or > 40 || !id.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
            throw new AgentError("BAD_ARGUMENT", "detector id: 1-40 letters, digits, '_' or '-'", null, new JsonObject { ["id"] = id });
    }

    // ---------------------------------------------------------------- lifecycle
    internal sealed record StateInfo(string State, string Why, string Next, List<string> Stale);

    /// <summary>The state of a detector and the one command that moves it on. fpNow: pass a current fingerprint to
    /// detect staleness (costs a window enumeration); null skips the check.</summary>
    internal static StateInfo StateOf(Detector d, bool checkEnv = true)
    {
        int nPos = CountSamples(d.Id, "pos"), nNeg = CountSamples(d.Id, "neg");
        string id = d.Id;
        if (d.Threshold == null)
        {
            if (nPos + nNeg == 0)
                return new("draft", "no samples yet",
                    d.Anchor != null || d.Schema == 1
                        ? $"detector sample {id} pos   (while the thing it means is on screen; 3+ times, also: detector record + detector label)"
                        : $"detector sample {id} pos", new());
            string why = d.Calibration?["reason"]?.GetValue<string>() ?? "not calibrated yet";
            string next = nPos < 3 || nNeg < 3
                ? $"detector sample {id} {(nPos < 3 ? "pos" : "neg")}   (have {nPos} pos / {nNeg} neg; need 3+ each, negatives should include look-alikes)"
                : $"detector calibrate {id}";
            return new("sampled", why, next, new());
        }
        var stale = new List<string>();
        JsonObject? fpNow = null;
        if (checkEnv && d.Fingerprint != null)
            stale = Anchor.Diff(d.Fingerprint, fpNow = Anchor.Fingerprint(d.Anchor));
        if (stale.Count > 0)
            return new("stale", "environment changed since calibration: " + string.Join("; ", stale),
                $"detector sample {id} pos and detector sample {id} neg (now, at least one each), then: detector verify {id}", stale);
        if (d.Schema == 1)
            return new("armed", "1.6 detector (calibrated before the lifecycle existed; kept usable)",
                $"optional: redefine with --anchor <process> and --meaning to get anchoring and a shadow trial", stale);
        if (d.Armed) return new("armed", (d.ArmedBy ?? "shadow trial passed") + AnchorNote(d, fpNow), "use it: watch '[{\"det\":\"" + id + "\",\"then\":[\"<key>\"],\"expect\":{\"det\":\"<success detector>\",\"withinMs\":2000}}]'", stale);
        var (labelled, real, falseFires) = ShadowCounts(d);
        bool running;
        lock (WatchLock) running = _watches.Any(w => w.Det == id && w.Shadow);
        if (falseFires > 0)
            return new("calibrated", $"shadow trial had {falseFires} false fire(s): the detector also fires when its meaning does not hold",
                $"detector review {id}   (marking a fire false adds it as a negative sample), then: detector calibrate {id}", stale);
        int unl = d.Shadow.Count - labelled;
        if (unl > 0)
            return new(running ? "shadow" : "calibrated", $"{unl} shadow fire(s) to review", $"detector review {id}", stale);
        if (running)
            return new("shadow", $"shadow trial running ({real} confirmed real fire(s) so far)", "do the real task now; then: detector review " + id, stale);
        return new("calibrated", "calibration passed; not yet tried live",
            $"watch '[{{\"det\":\"{id}\",\"shadow\":true}}]' --add   (shadow trial: notify-only, fires are saved for review)", stale);
    }

    /// <summary>An anchored detector whose window is not open now is idle, not stale: say so in "why".</summary>
    private static string AnchorNote(Detector d, JsonObject? fpNow) =>
        d.Anchor != null && fpNow != null && !fpNow.ContainsKey("anchorClient") ? $" (anchor window '{d.Anchor}' is not open now: watches on it are idle)" : "";

    internal static (int Labelled, int Real, int False) ShadowCounts(Detector d) =>
        (d.Shadow.Count(s => s.Real != null), d.Shadow.Count(s => s.Real == true), d.Shadow.Count(s => s.Real == false));

    internal static JsonObject Card(Detector d, bool full)
    {
        var st = StateOf(d);
        var cal = d.Calibration;
        var o = new JsonObject
        {
            ["id"] = d.Id, ["state"] = st.State, ["why"] = st.Why, ["next"] = st.Next,
            ["meaning"] = d.Meaning, ["notMeaning"] = d.NotMeaning,
            ["kind"] = d.Kind, ["anchor"] = d.Anchor ?? "(none: absolute screen pixels)",
            ["rect"] = new JsonArray(d.Rect.Select(v => (JsonNode)v).ToArray()),
            ["threshold"] = d.Threshold,
            ["margin"] = cal?["margin"]?.DeepClone(), ["heldOut"] = cal?["heldOut"]?["separated"]?.DeepClone(),
            ["samples"] = new JsonObject { ["pos"] = CountSamples(d.Id, "pos"), ["neg"] = CountSamples(d.Id, "neg") },
        };
        if (d.Fires > 0 || d.Confirmed + d.Unconfirmed > 0)
            o["outcomes"] = new JsonObject { ["fires"] = d.Fires, ["confirmed"] = d.Confirmed, ["unconfirmed"] = d.Unconfirmed, ["lastFire"] = d.LastFire };
        if (d.Shadow.Count > 0)
        {
            var (l, r, f) = ShadowCounts(d);
            o["shadow"] = new JsonObject { ["fires"] = d.Shadow.Count, ["reviewed"] = l, ["real"] = r, ["false"] = f };
        }
        var warns = Warnings(d, st);
        if (warns.Count > 0) o["warnings"] = warns;
        if (full)
        {
            o["keyColor"] = d.KeyColor; o["keyTol"] = d.KeyTol; o["color"] = d.Color; o["tol"] = d.Tol;
            o["lookalike"] = d.Lookalike != null; o["recipe"] = d.Recipe; o["schema"] = d.Schema;
            o["calibration"] = cal?.DeepClone(); o["fingerprint"] = d.Fingerprint?.DeepClone();
            o["armedBy"] = d.ArmedBy; o["folder"] = FolderOf(d.Id);
            if (st.Stale.Count > 0) o["staleBecause"] = new JsonArray(st.Stale.Select(s => (JsonNode)s).ToArray());
        }
        return o;
    }

    internal static JsonArray Warnings(Detector d, StateInfo? st = null)
    {
        var w = new JsonArray();
        void Add(string code, string msg, string next) => w.Add(new JsonObject { ["code"] = code, ["message"] = msg, ["next"] = next });
        if (d.Anchor == null)
            Add("UNANCHORED", "rect is in absolute screen pixels: if the window moves, the detector looks at the wrong place",
                $"detector add {d.Id} --anchor <process name> ... (rect relative to the window's client area), then sample and calibrate again");
        if (d.Schema >= 2 && string.IsNullOrWhiteSpace(d.NotMeaning))
            Add("NO_NOT_MEANING", "no notMeaning: say what a fire does NOT prove (field error E3: the prompt was on screen, the action still failed)",
                $"detector add {d.Id} ... --not-meaning \"...\"");
        if (d.Calibration?["margin"]?.GetValue<double>() is double m && d.Fire && m < 2 * d.MinMargin)
            Add("MARGIN_WEAK", $"calibration margin {m:0.###} is less than twice the minimum ({d.MinMargin})",
                $"add harder negatives and more positives (detector sample {d.Id} pos|neg), then: detector calibrate {d.Id}");
        if (d.Confirmed + d.Unconfirmed >= 3 && d.Unconfirmed * 3 > d.Confirmed + d.Unconfirmed)
            Add("OUTCOMES_UNCONFIRMED", $"{d.Unconfirmed} of {d.Confirmed + d.Unconfirmed} fires did not lead to the expected result",
                $"look at the saved frames of unconfirmed fires: events (type outcome, result unconfirmed) -> frames; the meaning may be wrong, or the action needs settling (settleMs)");
        return w;
    }

    /// <summary>1.6-compatible JSON (kept for list --json consumers) extended with the v1.7 state.</summary>
    public static JsonNode DetectorJson(Detector d) => Card(d, full: false);

    internal static int CountSamples(string id, string label)
    {
        string dir = Path.Combine(FolderOf(id), label);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.png").Length : 0;
    }

    /// <summary>detector-add: define (or redefine) a detector. Any change drops fire rights until it is recalibrated.</summary>
    public static JsonNode Add(JsonObject req)
    {
        string id = req["id"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector add needs 'id'");
        CheckId(id);
        Recipes.Apply(req);   // --recipe fills defaults (kind, keyTol, minMargin, ...) without overriding given values
        string kind = req["kind"]?.GetValue<string>() ?? "template";
        if (kind is not ("template" or "color")) throw new AgentError("BAD_ARGUMENT", "kind must be template or color");
        int[] rect = IntArr(req["rect"], 4) ?? throw new AgentError("BAD_ARGUMENT", "detector add needs 'rect' [x,y,w,h]");
        if (rect[2] <= 0 || rect[3] <= 0 || rect[2] * rect[3] > 1920 * 1080)
            throw new AgentError("BAD_ARGUMENT", "rect w,h must be positive and the area at most 1920x1080");
        string? meaning = req["meaning"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(meaning))
            throw new AgentError("MEANING_REQUIRED",
                "detector add needs --meaning: one sentence on what a fire means (e.g. \"the [E] Enter prompt is on screen\")",
                "add --meaning \"...\" and --not-meaning \"...\" (what a fire does NOT prove, e.g. \"that pressing E now will work\")");
        string? anchor = req["anchor"]?.GetValue<string>();
        Anchor.Resolved? anc = anchor != null ? Anchor.Require(anchor) : null;
        if (anc != null && (rect[0] < 0 || rect[1] < 0 || rect[0] + rect[2] > anc.W || rect[1] + rect[3] > anc.H))
            throw new AgentError("RECT_OUTSIDE_ANCHOR",
                $"rect {string.Join(",", rect)} is not inside the client area of '{anchor}' ({anc.W}x{anc.H}); with --anchor, rects are client-relative",
                $"subtract the client origin ({anc.X},{anc.Y}) from screen coordinates (windows shows it as \"client\")",
                new JsonObject { ["client"] = new JsonArray(anc.X, anc.Y, anc.W, anc.H) });
        var d = new Detector
        {
            Schema = 2, Id = id, Kind = kind, Rect = rect, Anchor = anchor, Meaning = meaning.Trim(),
            NotMeaning = req["notMeaning"]?.GetValue<string>()?.Trim(), Recipe = req["recipe"]?.GetValue<string>(),
            MinMargin = req["minMargin"]?.GetValue<double>() ?? 0.05,
        };
        string folder = FolderOf(id);
        Directory.CreateDirectory(folder);
        int ox = anc?.X ?? 0, oy = anc?.Y ?? 0;
        if (kind == "template")
        {
            d.KeyColor = req["keyColor"]?.GetValue<string>();
            if (d.KeyColor != null) DesktopOps.ParseHex(d.KeyColor);
            d.KeyTol = Math.Clamp(req["keyTol"]?.GetValue<int>() ?? 80, 8, 255);
            d.Template = SaveImageParam(req, "template", folder, "template.png", ox, oy)
                         ?? throw new AgentError("BAD_ARGUMENT", "template kind needs 'templateRect' [x,y,w,h] (captured now) or 'templateBase64'",
                             "detector suggest --from <png of a positive frame> --point x,y proposes a template rect and key color");
            d.Lookalike = SaveImageParam(req, "lookalike", folder, "lookalike.png", ox, oy);
            using (var t = new Bitmap(Path.Combine(folder, d.Template)))
                if (t.Width > rect[2] || t.Height > rect[3])
                    throw new AgentError("BAD_ARGUMENT", $"template {t.Width}x{t.Height} is larger than the detector rect {rect[2]}x{rect[3]}");
        }
        else
        {
            d.Color = req["color"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "color kind needs 'color' #RRGGBB");
            DesktopOps.ParseHex(d.Color);
            d.Tol = Math.Clamp(req["tol"]?.GetValue<int>() ?? 24, 0, 255);
        }
        lock (DetLock)
        {
            bool existed = Dets.TryGetValue(id, out var replaced);
            if (replaced != null && !ReferenceEquals(replaced, d)) replaced.ReplacedBy = d;
            Dets[id] = d;
            SaveDets();
            var card = Card(d, false);
            if (existed && CountSamples(id, "pos") + CountSamples(id, "neg") > 0)
                card["note"] = "redefined: existing samples were kept; samples of a different rect size are ignored by calibrate";
            card["replaced"] = existed;
            return card;
        }
    }

    private static string? SaveImageParam(JsonObject req, string name, string folder, string file, int ox, int oy)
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
            using var bmp = DesktopOps.CaptureBitmap(ox + r[0], oy + r[1], r[2], r[3]);
            bmp.Save(path, ImageFormat.Png);
            return file;
        }
        return null;
    }

    public static JsonNode Remove(string id)
    {
        lock (DetLock)
        {
            Get(id).Removed = true;
            Dets.Remove(id);
            SaveDets();
        }
        lock (WatchLock) Unregister(w => w.Det == id);
        return new JsonObject { ["removed"] = id, ["note"] = $"samples and templates stay in {FolderOf(id)}" };
    }

    /// <summary>detector list: one line per detector (state, meaning, margin, next).</summary>
    public static JsonNode List()
    {
        lock (DetLock)
        {
            var arr = new JsonArray();
            foreach (var d in Dets.Values.OrderBy(d => d.Id))
            {
                var st = StateOf(d);
                var line = new JsonObject
                {
                    ["id"] = d.Id, ["state"] = st.State, ["anchor"] = d.Anchor, ["meaning"] = d.Meaning,
                    ["margin"] = d.Calibration?["margin"]?.DeepClone(), ["next"] = st.Next,
                };
                if (d.Anchor == null) line["unanchored"] = true;
                if (d.Fires > 0) line["outcomes"] = $"{d.Confirmed} confirmed / {d.Unconfirmed} unconfirmed of {d.Fires} fires";
                arr.Add(line);
            }
            var res = new JsonObject { ["detectors"] = arr, ["dir"] = DetDir };
            if (arr.Count == 0) res["next"] = "start with a recipe: capabilities --task \"<what you want to react to>\"; or: detector record <name> --anchor <process> --rect x,y,w,h --for 60";
            return res;
        }
    }

    public static JsonNode Show(string id) { lock (DetLock) return Card(Get(id), full: true); }

    /// <summary>detector status: where is this detector in the build flow, and the next command.</summary>
    public static JsonNode StatusOf(string id)
    {
        lock (DetLock)
        {
            var d = Get(id);
            var st = StateOf(d);
            string[] order = { "draft", "sampled", "calibrated", "shadow", "armed" };
            int at = Array.IndexOf(order, st.State);
            var flow = new JsonArray();
            foreach (var (s, i) in order.Select((s, i) => (s, i)))
                flow.Add($"{(st.State == "stale" ? "?" : i < at ? "x" : i == at ? ">" : " ")} {s}");
            return new JsonObject { ["id"] = id, ["state"] = st.State, ["why"] = st.Why, ["next"] = st.Next, ["flow"] = flow };
        }
    }

    // ---------------------------------------------------------------- samples
    /// <summary>One line per sample in samples.jsonl: where it came from and under which environment.</summary>
    internal static void IndexSample(string id, string file, string label, string source, double score)
    {
        try
        {
            string fpHash;
            lock (DetLock) fpHash = FpHash(Anchor.Fingerprint(Dets.TryGetValue(id, out var d) ? d.Anchor : null));
            var line = new JsonObject
            {
                ["file"] = Path.GetFileName(file), ["label"] = label, ["source"] = source, ["fp"] = fpHash,
                ["score"] = Math.Round(score, 4), ["at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            };
            File.AppendAllText(Path.Combine(FolderOf(id), "samples.jsonl"), line.ToJsonString() + Environment.NewLine);
        }
        catch { /* the index is advisory */ }
    }

    internal static List<JsonObject> SampleIndex(string id)
    {
        string f = Path.Combine(FolderOf(id), "samples.jsonl");
        var list = new List<JsonObject>();
        if (!File.Exists(f)) return list;
        foreach (var line in File.ReadAllLines(f))
            try { if (JsonNode.Parse(line) is JsonObject o) list.Add(o); } catch { }
        return list;
    }

    internal static string FpHash(JsonObject fp) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fp.ToJsonString())))[..10];

    /// <summary>Capture the detector rect now (resolving the anchor), or throw ANCHOR_NOT_FOUND.</summary>
    internal static Bitmap CaptureDet(Detector d)
    {
        int[] r = Anchor.ScreenRect(d.Rect, d.Anchor) ?? throw new AgentError("ANCHOR_NOT_FOUND",
            $"anchor window '{d.Anchor}' of detector '{d.Id}' is not visible now", "bring the window up (not minimized), then retry",
            new JsonObject { ["anchor"] = d.Anchor, ["det"] = d.Id });
        return DesktopOps.CaptureBitmap(r[0], r[1], r[2], r[3]);
    }

    /// <summary>detector-sample: store a labelled sample. Default = capture the detector rect from the live screen now,
    /// which is the same path the watcher uses (the calibration lesson). A file may be given instead.</summary>
    public static JsonNode Sample(JsonObject req)
    {
        string id = req["id"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector sample needs 'id'");
        string label = req["label"]?.GetValue<string>() ?? "";
        if (label is not ("pos" or "neg")) throw new AgentError("BAD_ARGUMENT", "label must be pos or neg", $"detector sample {id} pos   (or neg)");
        Detector d;
        lock (DetLock) d = Get(id);
        string dir = Path.Combine(FolderOf(id), label);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"{label}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        var warnings = new JsonArray();
        string source = "live";
        Bitmap crop;
        if (req["undo"]?.GetValue<bool>() ?? false) return Undo(id, label);
        if (req["file"]?.GetValue<string>() is string file)
        {
            if (!File.Exists(file)) throw new AgentError("BAD_ARGUMENT", $"sample file not found: {file}", "check the path (in Git Bash quote Windows paths: 'C:\\...')", new JsonObject { ["file"] = file });
            Bitmap srcLoad;
            try { srcLoad = new Bitmap(file); }
            catch (Exception ex) { throw new AgentError("BAD_ARGUMENT", $"cannot read the image {file}: {ex.Message}", "pass a PNG (or JPG) file path", new JsonObject { ["file"] = file }); }
            using var src = srcLoad;
            source = "file";
            if (file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                source = "jpeg";
                warnings.Add(new JsonObject
                {
                    ["code"] = "JPEG_SAMPLE",
                    ["message"] = "lossy compression shifts template scores (by up to 0.15 in the field); the watcher scores raw frames",
                    ["next"] = $"prefer live samples (detector sample {id} {label}) or PNG files",
                });
            }
            int ox, oy;
            if (IntArr(req["origin"], 2) is int[] o) { ox = o[0]; oy = o[1]; }
            else if (src.Width == d.Rect[2] && src.Height == d.Rect[3]) { ox = d.Rect[0]; oy = d.Rect[1]; }
            else if (d.Anchor != null) { ox = 0; oy = 0; }   // anchored: the image is taken to be a client-area capture
            else { var vs = DesktopOps.VirtualScreenRect(); ox = vs.x; oy = vs.y; }
            var cr = new Rectangle(d.Rect[0] - ox, d.Rect[1] - oy, d.Rect[2], d.Rect[3]);
            if (cr.X < 0 || cr.Y < 0 || cr.Right > src.Width || cr.Bottom > src.Height)
                throw new AgentError("RECT_OUTSIDE_IMAGE",
                    $"the detector rect is not inside the image (image {src.Width}x{src.Height} at {ox},{oy})",
                    d.Anchor != null ? "pass --origin x,y = the client position of the image's top-left (0,0 for a client-area capture)"
                                     : "pass --origin x,y = the screen position of the image's top-left");
            crop = src.Clone(cr, PixelFormat.Format32bppArgb);
        }
        else crop = CaptureDet(d);
        using (crop)
        {
            crop.Save(path, ImageFormat.Png);
            double score;
            lock (DetLock) score = Score(d, crop);
            IndexSample(id, path, label, source, score);
            int nPos = CountSamples(id, "pos"), nNeg = CountSamples(id, "neg");
            var res = new JsonObject
            {
                ["id"] = id, ["label"] = label, ["path"] = path, ["score"] = Math.Round(score, 4),
                ["count"] = CountSamples(id, label), ["have"] = $"{nPos} pos / {nNeg} neg",
            };
            res["next"] = nPos < 3 || nNeg < 3
                ? $"detector sample {id} {(nPos < 3 ? "pos" : "neg")}   (3+ each; negatives: the empty scene AND look-alikes)"
                : $"detector calibrate {id}";
            // sanity check (field: a "negative" taken while the prompt was still on screen)
            if (label == "neg" && d.Threshold is double thN && score >= thN)
                warnings.Add(new JsonObject { ["code"] = "SAMPLE_LOOKS_POSITIVE", ["message"] = $"this negative scores {score:0.###}, at or above the threshold {thN:0.###}: is the thing still on screen?", ["next"] = $"if it was a mistake: detector sample {id} neg --undo" });
            if (label == "pos" && d.Threshold is double thP && score < thP)
                warnings.Add(new JsonObject { ["code"] = "SAMPLE_LOOKS_NEGATIVE", ["message"] = $"this positive scores {score:0.###}, below the threshold {thP:0.###}", ["next"] = $"if the thing was not on screen: detector sample {id} pos --undo; if it was, recalibrate with it" });
            if (warnings.Count > 0) res["warnings"] = warnings;
            return res;
        }
    }

    /// <summary>detector sample id pos|neg --undo: move the newest sample of that label aside (to discarded\); nothing is deleted.</summary>
    private static JsonNode Undo(string id, string label)
    {
        string dir = Path.Combine(FolderOf(id), label);
        var last = Directory.Exists(dir) ? new DirectoryInfo(dir).GetFiles("*.png").OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name).FirstOrDefault() : null;
        if (last == null) throw new AgentError("BAD_ARGUMENT", $"no {label} samples to undo", $"detector show {id}");
        string disc = Path.Combine(FolderOf(id), "discarded");
        Directory.CreateDirectory(disc);
        string to = Path.Combine(disc, last.Name);
        last.MoveTo(to, true);
        lock (DetLock) { var d = Get(id); d.TplCache = null; }
        int nPos = CountSamples(id, "pos"), nNeg = CountSamples(id, "neg");
        return new JsonObject
        {
            ["id"] = id, ["undone"] = last.Name, ["movedTo"] = to, ["have"] = $"{nPos} pos / {nNeg} neg",
            ["next"] = $"detector calibrate {id}   (calibration uses only the samples in pos\\ and neg\\)",
        };
    }

    /// <summary>detector-calibrate: score every sample; grant fire rights only if positives and negatives separate
    /// with at least minMargin (and there are at least minSamples of each). The threshold is the midpoint.
    /// v1.7: every third sample is held out; a threshold set on the rest must also classify the held-out ones.</summary>
    public static JsonNode Calibrate(JsonObject req)
    {
        string id = req["id"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "detector calibrate needs 'id'");
        int minSamples = Math.Max(1, req["minSamples"]?.GetValue<int>() ?? 3);
        lock (DetLock)
        {
            var d = Get(id);
            double minMargin = req["minMargin"]?.GetValue<double>() ?? d.MinMargin;
            d.MinMargin = minMargin;
            d.TplCache = d.LookCache = null;
            List<double> Scores(string label)
            {
                var list = new List<double>();
                string dir = Path.Combine(FolderOf(id), label);
                if (!Directory.Exists(dir)) return list;
                foreach (var f in Directory.GetFiles(dir, "*.png").OrderBy(f => f))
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

            // held-out check: threshold from 2/3 of the samples must separate the other third
            JsonObject? held = null;
            if (pos.Count >= 3 && neg.Count >= 3)
            {
                var pTr = pos.Where((_, i) => i % 3 != 2).ToList(); var pHo = pos.Where((_, i) => i % 3 == 2).ToList();
                var nTr = neg.Where((_, i) => i % 3 != 2).ToList(); var nHo = neg.Where((_, i) => i % 3 == 2).ToList();
                double thrTr = (pTr.Min() + nTr.Max()) / 2;
                int missed = pHo.Count(v => v < thrTr), falseHits = nHo.Count(v => v >= thrTr);
                bool sep = missed == 0 && falseHits == 0;
                held = new JsonObject
                {
                    ["nPos"] = pHo.Count, ["nNeg"] = nHo.Count, ["trainThreshold"] = Math.Round(thrTr, 4),
                    ["trainMargin"] = Math.Round(pTr.Min() - nTr.Max(), 4),
                    ["heldOutMargin"] = Math.Round(pHo.Min() - nHo.Max(), 4),
                    ["missed"] = missed, ["falseHits"] = falseHits, ["separated"] = sep,
                };
                if (why == null && !sep)
                    why = $"held-out check failed: a threshold set on 2/3 of the samples misclassifies {missed} held-out positive(s) and {falseHits} held-out negative(s); the samples do not cover the variation yet";
            }
            bool wasArmed = d.Armed;
            d.Fire = why == null;
            d.Threshold = d.Fire ? Math.Round((minPos + maxNeg) / 2, 4) : null;
            d.Armed = false; d.ArmedBy = null; d.Shadow.Clear();     // new threshold: earlier live evidence no longer applies
            if (d.Schema == 1) d.Schema = 2;                         // recalibrated under 1.7: the lifecycle applies from now on
            d.Fingerprint = d.Fire ? Anchor.Fingerprint(d.Anchor) : null;
            d.Calibration = new JsonObject
            {
                ["at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                ["nPos"] = pos.Count, ["nNeg"] = neg.Count,   // the closest calls are what matter: lowest positives, highest negatives
                ["posLowest"] = new JsonArray(pos.OrderBy(v => v).Take(5).Select(v => (JsonNode)v).ToArray()),
                ["negHighest"] = new JsonArray(neg.OrderByDescending(v => v).Take(5).Select(v => (JsonNode)v).ToArray()),
                ["minPos"] = double.IsNaN(minPos) ? null : minPos, ["maxNeg"] = double.IsNaN(maxNeg) ? null : maxNeg,
                ["margin"] = double.IsNaN(margin) ? null : Math.Round(margin, 4), ["minMargin"] = minMargin,
                ["heldOut"] = held, ["fire"] = d.Fire, ["reason"] = why,
            };
            SaveDets();
            if (!d.Fire) lock (WatchLock) Unregister(w => w.Det == id && w.Acts);
            var card = Card(d, false);
            card["calibration"] = d.Calibration.DeepClone();
            var warns = card["warnings"] as JsonArray ?? new JsonArray();
            if (d.Fire)
            {
                if (d.Kind == "template" && maxNeg < minPos / 2)
                    warns.Add(new JsonObject
                    {
                        ["code"] = "NO_HARD_NEGATIVES",
                        ["message"] = $"every negative is easy (highest {maxNeg:0.###} vs lowest positive {minPos:0.###}): look-alikes were not sampled",
                        ["next"] = $"put a look-alike on screen (another prompt in the same place/color) and: detector sample {id} neg; then calibrate again",
                    });
                var idx = SampleIndex(id);
                if (idx.Any(s => s["source"]?.GetValue<string>() == "jpeg"))
                    warns.Add(new JsonObject { ["code"] = "JPEG_SAMPLES", ["message"] = "some samples came from JPEG files", ["next"] = $"replace them with live samples (detector sample {id} pos|neg)" });
                string fpNow = FpHash(d.Fingerprint!);
                int other = idx.Count(s => s["fp"]?.GetValue<string>() is string h && h != fpNow);
                if (other > 0)
                    warns.Add(new JsonObject { ["code"] = "MIXED_ENVIRONMENT", ["message"] = $"{other} sample(s) were taken under a different screen/window environment", ["next"] = "fine if intended (robustness); otherwise resample under the current setup" });
                if (wasArmed)
                    warns.Add(new JsonObject { ["code"] = "REARM_NEEDED", ["message"] = "recalibration resets the shadow trial (the threshold changed)", ["next"] = $"watch '[{{\"det\":\"{id}\",\"shadow\":true}}]' --add" });
            }
            if (warns.Count > 0) card["warnings"] = warns;
            return card;
        }
    }

    /// <summary>detector verify: after the environment changed (stale), recalibrate on all samples, requiring at least
    /// one positive and one negative taken under the current environment. Keeps "armed" if it passes: the detector
    /// was proven live before, and new live samples confirm it still separates.</summary>
    public static JsonNode Verify(string id)
    {
        Detector d;
        lock (DetLock) d = Get(id);
        string now = FpHash(Anchor.Fingerprint(d.Anchor));
        var idx = SampleIndex(id).Where(s => s["fp"]?.GetValue<string>() == now).ToList();
        int p = idx.Count(s => s["label"]?.GetValue<string>() == "pos"), n = idx.Count(s => s["label"]?.GetValue<string>() == "neg");
        if (p < 1 || n < 1)
            throw new AgentError("VERIFY_NEEDS_SAMPLES", $"verify needs at least 1 positive and 1 negative sample taken in the current environment (have {p} / {n})",
                $"detector sample {id} pos   (while it holds) and detector sample {id} neg   (while it does not), then: detector verify {id}");
        bool armed, schema1;
        string? by;
        lock (DetLock) { armed = d.Armed; by = d.ArmedBy; schema1 = d.Schema == 1; }
        var res = (JsonObject)Calibrate(new JsonObject { ["id"] = id });
        lock (DetLock)
        {
            if (d.Fire && (armed || schema1)) { d.Armed = true; d.ArmedBy = (by ?? "1.6 calibration").Split(" | verified after an environment change")[0] + $" | verified after an environment change {DateTime.Now:yyyy-MM-dd}"; SaveDets(); }
            var card = Card(d, false);
            card["calibration"] = res["calibration"]?.DeepClone();
            card["verified"] = d.Fire;
            return card;
        }
    }

    /// <summary>detector arm --force: a human decision to skip the shadow trial (recorded as such).</summary>
    public static JsonNode ArmForce(string id, string reason)
    {
        lock (DetLock)
        {
            var d = Get(id);
            if (!d.Fire || d.Threshold == null)
                throw new AgentError("DETECTOR_UNCALIBRATED", $"detector '{id}' has not passed calibration", $"detector calibrate {id}");
            d.Armed = true; d.ArmedBy = "forced: " + reason;
            SaveDets();
            var c = Card(d, false);
            (c["warnings"] as JsonArray ?? (JsonArray)(c["warnings"] = new JsonArray())).Add(new JsonObject
            {
                ["code"] = "ARMED_WITHOUT_SHADOW", ["message"] = "armed without a live shadow trial: false fires are possible",
                ["next"] = "use watches with \"expect\" so every fire is checked",
            });
            return c;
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
            int[]? r = Anchor.ScreenRect(d.Rect, d.Anchor);
            if (r == null) { res[d.Id] = new JsonObject { ["score"] = null, ["anchor"] = "not found (window gone or minimized)" }; continue; }
            using var b = DesktopOps.CaptureBitmap(r[0], r[1], r[2], r[3]);
            double s;
            lock (DetLock) s = Score(d, b);
            res[d.Id] = new JsonObject { ["score"] = Math.Round(s, 4), ["threshold"] = d.Threshold, ["over"] = d.Threshold is double t && s >= t, ["screenRect"] = new JsonArray(r[0], r[1], r[2], r[3]) };
        }
        return new JsonObject { ["scores"] = res, ["ms"] = sw.ElapsedMilliseconds };
    }

    // ---------------------------------------------------------------- scoring
    public static double Score(Detector d, Bitmap img) => Score(d, img, false, out _);

    internal static unsafe double Score(Detector d, Bitmap img, bool track, out ColorTrack.Blob? blob, BlobSet? objects = null)
    {
        blob = null;
        int w = img.Width, h = img.Height;
        int stride = checked(w * 4);
        int size = checked(stride * h);
        byte[]? buf = null;
        try
        {
            var data = img.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                // Consume tightly packed colors directly while the bitmap is locked.
                // Keep the copy path for unusual layouts and longer template work.
                if (d.Kind == "color" && data.Stride == stride)
                {
                    var pixels = new ReadOnlySpan<byte>(data.Scan0.ToPointer(), size);
                    return track
                        ? ColorTrack.Measure(pixels, stride, w, h, DesktopOps.ParseHex(d.Color!), d.Tol, out blob, objects)
                        : ScorePixels(d, pixels, stride, w, h);
                }
                buf = ArrayPool<byte>.Shared.Rent(size);
                if (data.Stride == stride)
                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, size);
                else
                    for (int y = 0; y < h; y++)
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, buf, y * stride, stride);
            }
            finally { img.UnlockBits(data); }
            if (track && d.Kind == "color")
                return ColorTrack.Measure(buf, stride, w, h, DesktopOps.ParseHex(d.Color!), d.Tol, out blob, objects);
            return ScorePixels(d, buf, stride, w, h);
        }
        finally { if (buf != null) ArrayPool<byte>.Shared.Return(buf); }
    }

    private static double ScorePixels(Detector d, ReadOnlySpan<byte> buf, int stride, int w, int h)
    {
        if (d.Kind == "color")
        {
            var c = DesktopOps.ParseHex(d.Color!);
            int hit = ColorTrack.Count(buf, stride, w, h, c, d.Tol);
            return hit / ((double)w * h);
        }
        if (d.TplCache == null)
        {
            using (var t = new Bitmap(Path.Combine(FolderOf(d.Id), d.Template!))) { d.TplCache = Channel(d, t); d.TplW = t.Width; d.TplH = t.Height; }
            if (d.Lookalike != null)
                using (var l = new Bitmap(Path.Combine(FolderOf(d.Id), d.Lookalike))) { d.LookCache = Channel(d, l); d.LookW = l.Width; d.LookH = l.Height; }
        }
        // Only transient image channels are pooled. Cached templates need exact-length arrays for Prep.
        var img2 = ArrayPool<float>.Shared.Rent(w * h);
        try
        {
            FillChannel(d, buf, stride, w, h, img2);
            double s = Ncc.Max(img2, w, h, d.TplCache, d.TplW, d.TplH);
            if (d.LookCache != null && d.LookW <= w && d.LookH <= h) s -= Ncc.Max(img2, w, h, d.LookCache, d.LookW, d.LookH);
            return s;
        }
        finally { ArrayPool<float>.Shared.Return(img2); }
    }

    internal static (byte[] buf, int stride) Bytes(Bitmap b)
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
        FillChannel(d, buf, stride, w, h, o);
        return o;
    }

    private static void FillChannel(Detector d, ReadOnlySpan<byte> buf, int stride, int w, int h, float[] o)
    {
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
    }

    // ================================================================ plans (async timed keys)
    private static readonly PlanScheduler Plans = new(DesktopOps.KeyDown, DesktopOps.KeyUp,
        (gen, origin, reason) => AddEvent(reason == null
            ? new JsonObject { ["type"] = "plan-superseded", ["gen"] = gen, ["origin"] = origin, ["pressedAny"] = false }
            : new JsonObject { ["type"] = "plan-aborted", ["gen"] = gen, ["origin"] = origin, ["reason"] = reason }),
        DesktopOps.MoveRelative);
    internal sealed record Step(string Key, int Ms, int At);

    // The plan scheduler's busy window: plans note their busy span here so
    // the exclusive reservation that goal-run admission checks (SPEC-1) can
    // refuse while a plan is running or settling.
    private static long _planBusyUntilTicks;
    private static void NotePlanBusy(List<Step> steps, int delayMs)
    {
        int end = steps.Count == 0 ? 0 : steps.Max(x => x.At + x.Ms);
        long until = System.Diagnostics.Stopwatch.GetTimestamp() +
            (long)((delayMs + end + 2000) * (double)System.Diagnostics.Stopwatch.Frequency / 1000.0);
        System.Threading.Volatile.Write(ref _planBusyUntilTicks, until);
    }

    // ================================================================ SPEC-1 goal-run support
    /// <summary>Why a goal run may not take the shared reservation now, or
    /// null. Reuses the SPEC-2 canon (the watch list, the plan scheduler and
    /// its busy window); a goal run coexists with notify-only and shadow
    /// watches, but never with an acting watch, a running plan, or the
    /// all-shadow DXGI acquisition path (its non-shadow registrations would
    /// change how existing shadow watches are acquired).</summary>
    internal static string? GoalConflict()
    {
        lock (WatchLock)
        {
            if (_watches.Any(w => w.Acts)) return "an acting watch is registered";
            if (Plans.Held().Length > 0) return "a plan is holding keys";
            if (System.Diagnostics.Stopwatch.GetTimestamp() < System.Threading.Volatile.Read(ref _planBusyUntilTicks))
                return "a plan is running or settling";
            if (UseDxgi(DxgiShadow, _watches)) return "the all-shadow DXGI acquisition path is active";
            return null;
        }
    }

    /// <summary>The current definition of a detector (the end of its
    /// replacement chain), or null when the id is unknown.</summary>
    internal static Detector? GoalDetector(string id)
    {
        lock (DetLock) return Dets.TryGetValue(id, out var d) ? d.Current() : null;
    }

    internal static StateInfo GoalDetectorState(Detector d) => StateOf(d);

    /// <summary>A fresh goal observation: score one detector on the live
    /// screen now and compare with its calibrated threshold. Null when the
    /// detector is unknown, uncalibrated or its anchor is unavailable.</summary>
    internal static bool? GoalObserve(string id)
    {
        Detector d;
        lock (DetLock) { if (!Dets.TryGetValue(id, out d!)) return null; d = d.Current(); }
        if (d.Threshold is not double threshold) return null;
        var (score, _) = LiveScore(d, false);
        return score is double s ? s >= threshold : null;
    }

    /// <summary>Register one dedicated goal watch by reference. The watch is
    /// non-acting by construction; registration never replaces anything.</summary>
    internal static void RegisterGoalWatch(Watch w)
    {
        lock (WatchLock)
        {
            if (_watches.Any(x => x.Id == w.Id))
                throw new AgentError("BAD_ARGUMENT", $"a watch with id '{w.Id}' is already registered");
            _watches.Add(w);
            Monitor.PulseAll(WatchLock);
            if (_watcher == null)
            {
                _watcher = new Thread(WatchLoop) { IsBackground = true, Name = "watcher", Priority = ThreadPriority.AboveNormal };
                _watcher.Start();
            }
        }
    }

    /// <summary>Remove exactly the goal watch object that was registered
    /// (owner-unit deregistration: other owners' watches are untouched).</summary>
    internal static bool UnregisterGoalWatch(Watch w)
    {
        lock (WatchLock) return Unregister(x => ReferenceEquals(x, w)) > 0;
    }

    /// <summary>Start the goal run's single key send on the shared scheduler,
    /// with the caller's extra pre-press guard and monitor composed over the
    /// standard plan gates (STOP file, lease, lock state, foreground).</summary>
    internal static long StartGoalPlan(List<Step> steps, int delayMs, long hwnd, string origin, string owner,
        Func<string?> extraBlocked, Func<string?>? monitor)
    {
        long gen = Plans.Start(steps, delayMs, true, origin,
            () => PlanBlocked(owner, hwnd, null) ?? extraBlocked(), System.Diagnostics.Stopwatch.GetTimestamp(), monitor);
        NotePlanBusy(steps, delayMs);
        return gen;
    }

    internal static PlanScheduler.Dispatch? GoalLastDispatch() => Plans.LastWatchDispatch;

    internal static string[] GoalHeldKeys() => Plans.Held();

    /// <summary>Cancel the current plan (the goal run's own, under the
    /// reservation) without touching the busy window: supersede it with an
    /// empty plan, which also releases any keys it holds.</summary>
    internal static void GoalCancelPlan(string origin) => Plans.Start(new List<Step>(), 0, true, origin, () => null);

    internal static int GoalReleasePlanKeys() => Plans.ReleaseAll();

    public static List<Step> ParseSteps(JsonNode? node, int maxAt = 10000)
    {
        var list = new List<Step>();
        if (node is not JsonArray arr) return list;
        if (arr.Count > 32) throw new AgentError("BAD_ARGUMENT", "at most 32 steps");
        foreach (var n in arr)
        {
            string key; int ms = 50, at = 0;
            if (n is JsonObject o)
            {
                key = o["key"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "step needs 'key'");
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
            if (ms is < 10 or > 10000 || at < 0 || at > maxAt) throw new AgentError("BAD_ARGUMENT", $"step '{key}': ms 10..10000, at 0..{maxAt}");
            list.Add(new Step(key, ms, at));
        }
        return list;
    }

    internal static string? PlanBlocked(string owner, long guardHwnd, string? title)
    {
        if (RuntimeBlocked(owner) is string reason) return reason;
        if (title != null && !DesktopOps.ForegroundInfo().Title.StartsWith(title, StringComparison.Ordinal))
            return "guard title not in front";
        if (guardHwnd != 0 && NativeMethods.GetForegroundWindow().ToInt64() != guardHwnd)
            return "guard window not in front";
        return null;
    }

    internal static Func<string?> CursorGuard(int pixels, Func<System.Drawing.Point?> read)
    {
        if (pixels is < 1 or > 4096)
            throw new AgentError("BAD_ARGUMENT", "takeoverPx must be 1..4096");
        var start = read() ?? throw new InvalidOperationException("cursor unavailable");
        return () =>
        {
            if (read() is not { } point) return "cursor unavailable";
            double x = (double)point.X - start.X, y = (double)point.Y - start.Y;
            return x*x + y*y >= pixels*pixels ? "pointer takeover" : null;
        };
    }

    internal static long StartGuardedPlan(List<Step> steps, long hwnd, string owner, int pixels)
    {
        if (hwnd == 0 || steps.Count == 0)
            throw new AgentError("BAD_ARGUMENT", "guarded-plan requires hwnd and nonempty steps");
        var pointer = CursorGuard(pixels, () => NativeMethods.GetCursorPos(out var point) ? point : null);
        long nextFullCheck = 0;
        string? MonitorPlan()
        {
            if (pointer() is string reason) return reason;
            if (NativeMethods.GetForegroundWindow().ToInt64() != hwnd) return "guard window not in front";
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now < nextFullCheck) return null;
            nextFullCheck = now + System.Diagnostics.Stopwatch.Frequency / 125;
            return RuntimeBlocked(owner);
        }
        long gen = Plans.Start(steps, 0, true, "guarded-plan",
            () => PlanBlocked(owner, hwnd, null) ?? pointer(), monitor: MonitorPlan);
        NotePlanBusy(steps, 0);
        return gen;
    }

    public static long StartPlan(List<Step> steps, int delayMs, bool cancel, long guardHwnd,
        string origin, string owner, string? title = null, long captured = 0)
    {
        long gen = Plans.Start(steps, delayMs, cancel, origin, () => PlanBlocked(owner, guardHwnd, title), captured);
        NotePlanBusy(steps, delayMs);
        return gen;
    }

    public static JsonNode ReleaseAll(bool clearWatches)
    {
        // Emergency release has priority over an active goal run (SPEC-1):
        // it is asked to stop first.
        GoalRuns.RequestAbortAll("release-all");
        int n, cleared = 0;
        lock (WatchLock)
        {
            // Mark the watches first: a follow correction queued by a tick that copied them before
            // this clear is refused at dispatch, after Plans.ReleaseAll has dropped what was pending.
            if (clearWatches) cleared = Unregister(_ => true);
            n = Plans.ReleaseAll();
        }
        return new JsonObject { ["released"] = n, ["watchesCleared"] = cleared };
    }

    // ================================================================ watches
    internal sealed class Watch
    {
        public string Id = "", Det = "", Owner = "default";
        public List<Step> Then = new();
        public bool Once = true, ReleaseHeld = true, SaveFrames, Shadow, AllowCalibrated;
        public int RefireMs = 500, SettleMs;
        public DateTime? Expires;
        public string? RequireFg;          // foreground title prefix
        public long RequireHwnd;           // or an exact window
        public int[]? FrameRect;
        public string? ExpectDet;          // v1.7: outcome detector
        public int ExpectWithinMs = 2000;
        public double? ExpectMin;          // v1.7: provisional threshold for a success detector not calibrated yet
        public bool Edge;                  // v1.7: fire once per appearance (score must fall below the threshold first)
        public bool WasOver;
        public ColorTrack? Track;
        public MultiTrack? Multi;
        public AutoColor? ColorRoute;
        public FollowProgram? Follow;
        internal FollowLane? Lane;
        internal bool DxgiLive;
        public PlanScheduler? Input;          // set only for a non-shadow follow (follow.input)
        public Func<string?>? InputBlocked;   // the same gates as a fire, checked before every move
        // Set (under WatchLock) when the watch leaves the armed list: cleared, replaced, expired, fired once.
        public volatile bool Removed;
        /// <summary>Gate of the watch itself, checked right before each correction is sent: a cleared or
        /// expired watch sends nothing even if a tick that copied it queued a move.</summary>
        internal string? LiveBlock()
        {
            if (Removed) return "WATCH_REMOVED";
            if (Expires is DateTime e && DateTime.Now > e) return "WATCH_EXPIRED";
            return null;
        }
        /// <summary>A fire of this watch starts a key plan. A follow-only watch (no then, releaseHeld false)
        /// acts through mouse corrections alone and must not supersede a plan that is running.</summary>
        internal bool StartsPlan => Then.Count > 0 || ReleaseHeld;
        internal void ConfigureFollow(JsonNode config, int[]? rect = null)
        {
            if (Track == null)
                throw new AgentError("BAD_ARGUMENT", "follow requires a color watch with trackMs");
            if (!Shadow && RequireHwnd == 0)
                throw new AgentError("BAD_ARGUMENT", "follow on a non-shadow watch sends mouse input: set requireHwnd to the window that receives it");
            Follow = FollowProgram.Parse(config, Multi != null, rect, !Shadow);
            if (Follow.Stages != null)
                Follow.Stages.Changed = (stage, complete) => AddEvent(new JsonObject
                {
                    ["type"] = "follow-stage", ["id"] = Id, ["det"] = Det, ["stage"] = stage, ["complete"] = complete
                });
            Follow.AlignmentChanged = aligned => AddEvent(new JsonObject
            {
                ["type"] = "follow-alignment", ["id"] = Id, ["det"] = Det, ["aligned"] = aligned
            });
            Follow.Changed = state => AddEvent(new JsonObject
            {
                ["type"] = "follow-state", ["id"] = Id, ["det"] = Det, ["state"] = state
            });
        }
        private bool _visible;
        internal void Observe(ColorTrack.Blob? blob, long captured = 0, int width = 0, int height = 0)
        {
            if (Lane != null) Lane.Offer(blob, captured, width, height);
            else Decide(blob, captured, width, height, 0);
        }
        internal void Decide(ColorTrack.Blob? blob, long captured, int width, int height, long version)
        {
            if (Track == null) return;
            var position = Track.Update(blob, captured, width, height);
            if (Follow != null)
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                double x = (width - 1) / 2.0, y = (height - 1) / 2.0;
                var output = Multi != null && captured != 0
                    ? Follow.UpdateGroup(Multi, captured, now, x, y)
                    : Follow.Update(position, captured, now, x, y);
                // A shadow watch never reaches here with Input set; check anyway.
                if (!Shadow && Input != null && Follow.Input is { } mouse && mouse.Next(output) is { } counts)
                    {
                        var gate = InputBlocked;
                        Input.Move(counts.Dx, counts.Dy, () => LiveBlock() ??
                            (gate == null ? "NO_INPUT_GATE" : gate()) ?? Lane?.Check(version, captured),
                            reason => { mouse.Done(reason); if (reason == null) Lane?.Record(captured); });
                    }
            }
            if (_visible == position.HasValue) return;
            _visible = position.HasValue;
            var ev = new JsonObject
            {
                ["type"] = _visible ? "track-found" : "track-lost", ["id"] = Id, ["det"] = Det
            };
            if (position is { } p)
            {
                ev["x"] = Math.Round(p.X, 2);
                ev["y"] = Math.Round(p.Y, 2);
            }
            AddEvent(ev);
        }
        public DateTime Last = DateTime.MinValue;
        public double MaxScore = double.NaN;
        public int FireCount;
        public bool Acts => !Shadow && (Then.Count > 0 || ReleaseHeld || Follow?.Input != null);
    }

    internal static readonly object WatchLock = new();
    private static readonly List<Watch> _watches = new();
    private static Thread? _watcher;

    private static readonly ShadowPacing Pacing = new();
    private static volatile int _intervalMs = 15;
    private static readonly bool PeriodicWatch = Environment.GetEnvironmentVariable("AHK_WATCH_PERIODIC") == "1";
    // The optional installer enables only shadow recognition. Explicit
    // environment overrides (including 0) still take precedence.
    private static readonly bool VisionProfile = File.Exists(Path.Combine(Server.BaseDir, "vision.enabled"));
    internal static bool VisionFlag(string name) =>
        (Environment.GetEnvironmentVariable(name) ?? (VisionProfile ? "1" : "0")) == "1";
    private static readonly bool Adaptive = VisionFlag("AHK_WATCH_ADAPTIVE");
    private static readonly bool Regions = VisionFlag("AHK_WATCH_REGIONS");
    private static readonly bool DxgiShadow = VisionFlag("AHK_WATCH_DXGI_SHADOW");
    private static readonly bool DxgiEvents = Environment.GetEnvironmentVariable("AHK_WATCH_DXGI_EVENTS") == "1";
    private static readonly bool DxgiAsync = Environment.GetEnvironmentVariable("AHK_WATCH_DXGI_ASYNC") == "1";
    private static readonly bool AutoGpuColor = Environment.GetEnvironmentVariable("AHK_WATCH_AUTO_COLOR") == "1";
    private static readonly bool AutoGpuTrack = VisionFlag("AHK_WATCH_AUTO_TRACK");
    internal static bool UseEvents(bool enabled, int interval, List<Watch> watches) =>
        interval == 4 && UseDxgi(enabled, watches) && watches.All(w => w.Edge);
    private static bool EventMode(List<Watch> watches) =>
        UseEvents(DxgiEvents && DxgiShadow && PeriodicWatch, _intervalMs, watches);
    private static readonly bool PrepareGpuTrack = AutoGpuTrack &&
        Environment.GetEnvironmentVariable("AHK_WATCH_PREPARE_TRACK") == "1";
    private static readonly ShadowCapture ShadowScreen = new(() => new DxgiCapture(PrepareGpuTrack), DesktopOps.CaptureBitmap);
    internal static bool UseDxgi(bool enabled, List<Watch> watches) =>
        enabled && watches.Count > 0 && watches.All(w => w.Shadow);
    private static long _ticks; private static double _tickMsSum, _tickMsMax;
    private static readonly Dictionary<string, double> _lastScores = new();

    /// <summary>watch: replace (or with add=true extend) the armed watches of the server.</summary>
    public static JsonNode SetWatches(JsonObject req, string owner)
    {
        var parsed = new List<Watch>();
        var warnings = new JsonArray();
        int i = 0;
        foreach (var n in req["watches"] as JsonArray ?? new JsonArray())
        {
            var o = n as JsonObject ?? throw new AgentError("BAD_ARGUMENT", "each watch is an object");
            string det = o["det"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "watch needs 'det'");
            bool shadow = o["shadow"]?.GetValue<bool>() ?? false;
            var w = new Watch
            {
                Id = o["id"]?.GetValue<string>() ?? $"w{i}:{det}", Det = det, Owner = owner, Shadow = shadow,
                Then = shadow ? new() : ParseSteps(o["then"], 3000),
                Once = o["once"]?.GetValue<bool>() ?? (!shadow && o["follow"] == null),
                RefireMs = Math.Clamp(o["refireMs"]?.GetValue<int>() ?? (shadow ? 1500 : 500), 50, 60000),
                SettleMs = Math.Clamp(o["settleMs"]?.GetValue<int>() ?? 0, 0, 3000),
                ReleaseHeld = !shadow && (o["releaseHeld"]?.GetValue<bool>() ?? true),
                RequireFg = o["requireFg"]?.GetValue<string>(),
                RequireHwnd = o["requireHwnd"]?.GetValue<long>() ?? 0,
                FrameRect = IntArr(o["frameRect"], 4),
                AllowCalibrated = o["allowCalibrated"]?.GetValue<bool>() ?? false,
            };
            if (shadow && o["then"] is JsonArray ta && ta.Count > 0)
                throw new AgentError("BAD_ARGUMENT", "a shadow watch never presses keys: remove \"then\"", "watch '[{\"det\":\"" + det + "\",\"shadow\":true}]' --add");
            if (o["expect"] is JsonObject ex)
            {
                w.ExpectDet = ex["det"]?.GetValue<string>() ?? throw new AgentError("BAD_ARGUMENT", "expect needs 'det'");
                w.ExpectWithinMs = Math.Clamp(ex["withinMs"]?.GetValue<int>() ?? 2000, 100, 60000);
                w.ExpectMin = ex["minScore"]?.GetValue<double>();
            }
            // field (v0.7 trials): a shadow watch on a prompt that stays up fired every 1.5 s -> 11 identical fires to review
            w.Edge = o["edge"]?.GetValue<bool>() ?? shadow;
            w.SaveFrames = o["saveFrames"]?.GetValue<bool>() ?? (shadow || w.ExpectDet != null);
            if (o["ttlMs"]?.GetValue<int>() is int ttl && ttl > 0) w.Expires = DateTime.Now.AddMilliseconds(Math.Min(ttl, 3_600_000));
            lock (DetLock)
            {
                var d = Get(det);
                if (o["trackMs"] is JsonNode lead)
                {
                    if ((!shadow && o["follow"] == null) || d.Kind != "color" || lead is not JsonValue value ||
                        !value.TryGetValue<int>(out int ms) || ms is < 0 or > 100)
                        throw new AgentError("BAD_ARGUMENT", "trackMs requires a color watch that is shadow or has follow, and an integer 0..100");
                    w.Track = new ColorTrack(ms);
                    if (o["trackCount"] is JsonNode count)
                    {
                        if (count is not JsonValue v || !v.TryGetValue<int>(out int nObjects) ||
                            nObjects is < 2 or > 8)
                            throw new AgentError("BAD_ARGUMENT", "trackCount requires 2..8");
                        w.Multi = new MultiTrack(nObjects, ms);
                        w.Multi.VisibilityChanged = (objectId, visible) => AddEvent(new JsonObject
                        {
                            ["type"] = visible ? "object-found" : "object-lost",
                            ["id"] = w.Id, ["det"] = w.Det, ["objectId"] = objectId
                        });
                    }
                }
                else if (o["trackCount"] != null) throw new AgentError("BAD_ARGUMENT", "trackCount requires trackMs");
                if (o["follow"] is JsonNode follow) w.ConfigureFollow(follow, d.Rect);
                if (DxgiShadow && w.Shadow && w.Edge && d.Kind == "color" &&
                    (w.Track == null ? AutoGpuColor : AutoGpuTrack))
                    w.ColorRoute = new AutoColor();
                if (d.Threshold == null)
                    throw new AgentError("DETECTOR_UNCALIBRATED", $"detector '{det}' has no threshold yet", StateOf(d, false).Next, new JsonObject { ["det"] = det, ["state"] = StateOf(d, false).State });
                var st = StateOf(d);
                if (st.State == "stale")
                    throw new AgentError("DETECTOR_STALE", $"detector '{det}' is stale: {st.Why}", st.Next,
                        new JsonObject { ["det"] = det, ["changed"] = new JsonArray(st.Stale.Select(s => (JsonNode)s).ToArray()) });
                if (w.Acts && !d.Fire)
                    throw new AgentError("DETECTOR_NO_FIRE_RIGHTS",
                        $"detector '{det}' has no fire rights, so a watch on it may not press or release keys", st.Next,
                        new JsonObject { ["det"] = det, ["calibration"] = d.Calibration?.DeepClone() });
                if (w.Acts && st.State != "armed")
                {
                    if (!w.AllowCalibrated)
                        throw new AgentError("DETECTOR_NOT_ARMED",
                            $"detector '{det}' is {st.State}, not armed: it passed calibration on samples but has not been tried live",
                            $"shadow trial first: watch '[{{\"det\":\"{det}\",\"shadow\":true}}]' --add, do the task, then detector review {det}; or accept the risk with \"allowCalibrated\":true in this watch",
                            new JsonObject { ["det"] = det, ["state"] = st.State });
                    warnings.Add(new JsonObject
                    {
                        ["code"] = "ACTING_ON_CALIBRATED", ["message"] = $"'{det}' acts without a shadow trial (allowCalibrated)",
                        ["next"] = w.ExpectDet == null ? "add \"expect\":{\"det\":\"<success detector>\",\"withinMs\":2000} so the fire is checked" : "check the outcome events after it fires",
                    });
                }
                w.DxgiLive = o["dxgiLive"]?.GetValue<bool>() ?? false;
                if (w.DxgiLive || o.ContainsKey("decisionMs") || o.ContainsKey("inputMs"))
                {
                    int decision = o["decisionMs"]?.GetValue<int>() ?? 8;
                    int input = o["inputMs"]?.GetValue<int>() ?? 12;
                    int age = o["follow"]?["maxDecisionMs"]?.GetValue<int>() ?? 32;
                    if (w.Follow == null || w.Multi != null || w.StartsPlan || decision is < 1 or > 100 ||
                        input is < 4 or > 100 || w.Expires == null || o["ttlMs"]!.GetValue<int>() > 60000)
                        throw new AgentError("BAD_ARGUMENT", "single follow only, releaseHeld=false, no then, ttlMs 1..60000, decisionMs 1..100, inputMs 4..100");
                    if (w.DxgiLive && w.Shadow)
                        throw new AgentError("BAD_ARGUMENT", "dxgiLive is for acting follow only, omit for shadow");
                    if (!w.Shadow)
                    {
                        var (_, real, bad) = ShadowCounts(d);
                        if (!d.Armed || !d.Fire || real < 3 || bad > 0 || w.AllowCalibrated || d.Anchor == null ||
                            Anchor.Resolve(d.Anchor)?.Hwnd != w.RequireHwnd ||
                            NativeMethods.GetForegroundWindow().ToInt64() != w.RequireHwnd)
                            throw new AgentError("DETECTOR_NOT_ARMED", "use reviewed, armed detector with matching foreground anchor and requireHwnd");
                    }
                    w.Lane = new FollowLane(w, decision, input, age);
                }
                if (w.Follow?.Input != null)
                {
                    w.Input = Plans;
                    w.InputBlocked = InputGate(w, d);
                }
                if (d.Anchor == null)
                    warnings.Add(new JsonObject { ["code"] = "UNANCHORED", ["message"] = $"'{det}' uses absolute screen pixels; it breaks if the window moves", ["next"] = $"detector show {det}" });
                if (w.ExpectDet != null)
                {
                    var e = Get(w.ExpectDet);
                    if (e.Threshold == null && w.ExpectMin == null)
                        throw new AgentError("DETECTOR_UNCALIBRATED", $"expect detector '{w.ExpectDet}' has no threshold yet",
                            $"a success state often cannot be sampled before the first success: give expect a provisional threshold, e.g. \"expect\":{{\"det\":\"{w.ExpectDet}\",\"minScore\":0.5}} (detector probe {w.ExpectDet} shows today's score), and sample it once it has happened",
                            new JsonObject { ["det"] = w.ExpectDet });
                    if (e.Threshold == null)
                        warnings.Add(new JsonObject
                        {
                            ["code"] = "EXPECT_PROVISIONAL", ["message"] = $"outcomes use the provisional minScore {w.ExpectMin} because '{w.ExpectDet}' is not calibrated",
                            ["next"] = $"after the first confirmed outcome: detector sample {w.ExpectDet} pos (success on screen); later neg; then calibrate {w.ExpectDet}",
                        });
                }
                else if (w.Acts)
                    warnings.Add(new JsonObject
                    {
                        ["code"] = "NO_EXPECT", ["message"] = "this watch acts but declares no expected outcome: you will not know whether the action worked",
                        ["next"] = "add \"expect\":{\"det\":\"<detector of the success state>\",\"withinMs\":2000}",
                    });
                if (w.Acts && w.SettleMs == 0 && w.ReleaseHeld)
                    warnings.Add(new JsonObject
                    {
                        ["code"] = "NO_SETTLE", ["message"] = "settleMs is 0: keys are pressed while things may still be moving (field: 12/23 boarded without settling, 8/10 with 250 ms)",
                        ["next"] = "consider \"settleMs\":250 or more if the target has inertia",
                    });
            }
            parsed.Add(w); i++;
        }
        int? requestedInterval = req["intervalMs"]?.GetValue<int>();
        lock (WatchLock)
        {
            bool adding = req["add"]?.GetValue<bool>() ?? false;
            if ((parsed.Any(w => w.DxgiLive) || adding && _watches.Any(w => w.DxgiLive)) &&
                parsed.Count + (adding ? _watches.Count : 0) != 1)
                throw new AgentError("BAD_ARGUMENT", "dxgiLive requires an exclusive watch");
            if (!adding) Unregister(_ => true);
            foreach (var w in parsed) { Unregister(x => x.Id == w.Id); _watches.Add(w); }
            int minimum = (PeriodicWatch && UseDxgi(DxgiShadow, _watches)) ||
                (_watches.Count == 1 && _watches[0].DxgiLive) ? 4 : 10;
            _intervalMs = Math.Clamp(requestedInterval ?? _intervalMs, minimum, 1000);
            if (_watches.Count > 0) Monitor.PulseAll(WatchLock);
            if (_watches.Count > 0 && _watcher == null)
            {
                _watcher = new Thread(WatchLoop) { IsBackground = true, Name = "watcher", Priority = ThreadPriority.AboveNormal };
                _watcher.Start();
            }
            var res = new JsonObject
            {
                ["armed"] = new JsonArray(_watches.Select(w => (JsonNode)w.Id).ToArray()), ["intervalMs"] = _intervalMs,
                ["next"] = parsed.Any(w => w.Shadow)
                    ? "do the real task; each shadow fire is saved. Then: detector review <id>"
                    : $"events --since {NextSeq}   (fires, outcomes, watch-expired)",
            };
            if (warnings.Count > 0) res["warnings"] = warnings;
            return res;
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
                    ["releaseHeld"] = w.ReleaseHeld, ["once"] = w.Once, ["shadow"] = w.Shadow, ["edge"] = w.Edge, ["expect"] = w.ExpectDet,
                    ["fires"] = w.FireCount, ["maxScore"] = double.IsNaN(w.MaxScore) ? null : Math.Round(w.MaxScore, 4),
                    ["expiresInMs"] = w.Expires is DateTime e ? (int)(e - now).TotalMilliseconds : null,
                }).ToArray()),
                ["adaptive"] = Adaptive, ["backoffMs"] = Pacing.ExtraMs, ["intervalMs"] = _intervalMs, ["ticks"] = _ticks,
                ["vision"] = new JsonObject
                {
                    ["shadowConfigured"] = DxgiShadow, ["trackConfigured"] = AutoGpuTrack,
                    ["momentsConfigured"] = VisionFlag("AHK_WATCH_GPU_MOMENTS"),
                    ["dllPresent"] = File.Exists(Path.Combine(AppContext.BaseDirectory, "ahk_dxgi.dll"))
                },
                ["dxgiLive"] = _watches.Any(w => w.DxgiLive),
                ["lanes"] = new JsonObject(_watches.Where(w => w.Lane != null)
                    .Select(w => KeyValuePair.Create(w.Id, (JsonNode?)w.Lane!.Stats()))),
                ["cleanRegions"] = Interlocked.Read(ref ShadowScreen.CleanRegions),
                ["dxgiShadow"] = UseDxgi(DxgiShadow, _watches),
                ["autoColor"] = _watches.Count == 1 && !(DxgiAsync && EventMode(_watches))
                    ? _watches[0].ColorRoute?.Status() : null,
                ["tracks"] = new JsonObject(_watches.Where(w => w.Track != null)
                    .Select(w => KeyValuePair.Create(w.Id, (JsonNode?)w.Track!.Snapshot(System.Diagnostics.Stopwatch.GetTimestamp())))),
                ["objects"] = new JsonObject(_watches.Where(w => w.Multi != null)
                    .Select(w => KeyValuePair.Create(w.Id, (JsonNode?)w.Multi!.Snapshot(System.Diagnostics.Stopwatch.GetTimestamp())))),
                ["follow"] = new JsonObject(_watches.Where(w => w.Follow != null)
                    .Select(w => KeyValuePair.Create(w.Id, (JsonNode?)w.Follow!.Snapshot()))),
                ["dxgiEvents"] = EventMode(_watches),
                ["dxgiAsync"] = DxgiAsync && EventMode(_watches) && _watches.Count == 1,
                ["dxgiDelivered"] = Interlocked.Read(ref ShadowScreen.Queue.Delivered),
                ["dxgiDropped"] = Interlocked.Read(ref ShadowScreen.Queue.Dropped),
                ["dxgiQueueFull"] = Interlocked.Read(ref ShadowScreen.Queue.Full),
                ["dxgiDeferred"] = Interlocked.Read(ref ShadowScreen.Queue.Deferred),
                ["dxgiFrames"] = Interlocked.Read(ref ShadowScreen.Frames),
                ["dxgiFallbackCrops"] = Interlocked.Read(ref ShadowScreen.Fallbacks),
                ["dxgiSkippedScores"] = Interlocked.Read(ref ShadowScreen.Skipped),
                ["dxgiErrors"] = Interlocked.Read(ref ShadowScreen.Errors),
                ["dxgiLastError"] = ShadowScreen.LastError,
                ["lastWatchDispatch"] = Plans.LastWatchDispatch is { } dispatch ? new JsonObject
                {
                    ["plan"] = dispatch.Generation, ["origin"] = dispatch.Origin,
                    ["requestedDelayMs"] = dispatch.RequestedDelayMs,
                    ["captureToSendMs"] = Math.Round(dispatch.CaptureToSendMs, 3),
                } : null,
                ["tickMsMean"] = _ticks > 0 ? Math.Round(_tickMsSum / _ticks, 2) : null, ["tickMsMax"] = Math.Round(_tickMsMax, 2),
                ["lastScores"] = new JsonObject(_lastScores.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)Math.Round(kv.Value, 4)))),
                ["held"] = new JsonArray(Plans.Held().Select(k => (JsonNode)k).ToArray()),
                ["nextEvent"] = NextSeq,
                ["goal"] = GoalRuns.StatusJson(),
            };
        }
    }

    private static JsonArray StepsJson(List<Step> s) =>
        new(s.Select(x => (JsonNode)new JsonObject { ["key"] = x.Key, ["ms"] = x.Ms, ["at"] = x.At }).ToArray());

    /// <summary>Score a detector on the live screen now; null if its anchor window is not available.</summary>
    private static (double? Score, Bitmap? Crop) LiveScore(Detector d, bool keepCrop)
    {
        int[]? r = Anchor.ScreenRect(d.Rect, d.Anchor);
        if (r == null) return (null, null);
        var b = DesktopOps.CaptureBitmap(r[0], r[1], r[2], r[3]);
        double s;
        lock (DetLock) s = Score(d, b);
        if (keepCrop) return (s, b);
        b.Dispose();
        return (s, null);
    }

    // Owned by one watcher thread. Keep capacity across iterations but
    // release all registrations, scores and images before sleeping.
    internal sealed class WatchBuffers : IDisposable
    {
        internal readonly List<Watch> Watches = new();
        internal readonly Dictionary<string, double> Scores = new();
        internal readonly Dictionary<string, (Bitmap Image, long Captured)> Crops = new();
        private readonly HashSet<string> _visited = new();
        internal bool First(string detector) => _visited.Add(detector);

        public void Dispose()
        {
            Watches.Clear();
            Scores.Clear();
            Crops.Clear();
            _visited.Clear();
        }
    }

    private static void WatchLoop()
    {
        var objects = new BlobSet();
        var storage = new WatchBuffers();
        var desktopFrame = new ReflexTick(DesktopOps.CaptureBitmap);
        var shadowFrame = new ReflexTick(ShadowScreen.Capture);
        GuardedCapture.JsonInfo? liveInfo = null;
        var liveFrame = new ReflexTick((x,y,w,h) =>
        {
            var result = GuardedCapture.Capture(x,y,w,h,false);
            liveInfo = result.Info;
            return result.Image;
        });
        double previousMs = 0;
        LatencyMode.EnterReflexThread();   // opt-in MMCSS "Games" (AHK_REFLEX_MMCSS=1); otherwise stays AboveNormal
        bool lowLatency = false;
        while (true)
        {
            int delay;
            lock (WatchLock)
            {
                while (_watches.Count == 0)
                {
                    if (lowLatency) { LatencyMode.Arm(false); lowLatency = false; }
                    Pacing.Update(_intervalMs, 0, false);
                    ShadowScreen.Dispose();
                    previousMs = 0;
                    Monitor.Wait(WatchLock);
                }
                if (!lowLatency && LatencyMode.MmcssEnabled) { LatencyMode.Arm(true); lowLatency = true; }
                bool paced = Adaptive && _watches.TrueForAll(w => w.Shadow);
                if (!paced) Pacing.Update(_intervalMs, 0, false);
                delay = ShadowScreen.Delay(_intervalMs, previousMs, PeriodicWatch || _watches.Count == 1 && _watches[0].DxgiLive, EventMode(_watches)) + Pacing.ExtraMs;
            }
            if (delay > 0) Thread.Sleep(delay);
            previousMs = 0;
            using var buffers = storage;
            var ws = buffers.Watches;
            bool events;
            lock (WatchLock)
            {
                ws.AddRange(_watches);
                events = EventMode(ws);
            }
            if (ws.Count == 0) continue;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            bool dxgi = UseDxgi(DxgiShadow, ws);
            bool asyncRead = DxgiAsync && events && ws.Count == 1;
            if (dxgi) ShadowScreen.Begin(ws.All(w => w.Edge), events, asyncRead ? ws[0] : null);
            else ShadowScreen.Dispose();
            long processing = dxgi && Adaptive ? System.Diagnostics.Stopwatch.GetTimestamp() : started;
            bool live = ws.Count == 1 && ws[0].DxgiLive;
            bool regions = Regions && dxgi && !asyncRead && ws.Count == 1 && ws[0].Edge && ws[0].Follow == null;
            if (!regions) ShadowScreen.InvalidateRegion();
            using var frame = dxgi ? shadowFrame : live ? liveFrame : desktopFrame;
            var now = DateTime.Now;
            var scores = buffers.Scores;
            var crops = buffers.Crops;
            bool tracking = ws.Exists(w => w.Track != null);
            try
            {
                foreach (var registration in ws)
                {
                    var det = registration.Det;
                    if (!buffers.First(det)) continue;
                    Detector d;
                    lock (DetLock) { if (!Dets.TryGetValue(det, out d!)) { ResetTrack(det); continue; } }
                    int[]? r = Anchor.ScreenRect(d.Rect, d.Anchor);
                    if (r == null)
                    {   // anchored and the window is gone/minimized: idle, never score whatever is there now
                        ResetTrack(det);
                        if (!d.AnchorLost) { d.AnchorLost = true; AddEvent(new JsonObject { ["type"] = "anchor-lost", ["det"] = det, ["anchor"] = d.Anchor }); }
                        continue;
                    }
                    if (d.AnchorLost) { d.AnchorLost = false; AddEvent(new JsonObject { ["type"] = "anchor-found", ["det"] = det, ["anchor"] = d.Anchor }); }
                    if (registration.Lane != null && !registration.Shadow &&
                        (registration.LiveBlock() != null || d.Anchor == null ||
                         Anchor.Resolve(d.Anchor)?.Hwnd != registration.RequireHwnd ||
                         NativeMethods.GetForegroundWindow().ToInt64() != registration.RequireHwnd))
                    { ResetTrack(det); continue; }
                    if (regions && ShadowScreen.Clean(registration, r)) continue;
                    if (dxgi && !ShadowScreen.ShouldScore(r))
                    {
                        if (tracking)
                            foreach (var w in ws)
                                if (w.Det == det) w.Follow?.Expire(System.Diagnostics.Stopwatch.GetTimestamp());
                        continue;
                    }
                    if (dxgi && !asyncRead && ws.Count == 1 && ws[0].ColorRoute is { } route &&
                        d.Kind == "color" && ShadowScreen.Owns(r) && ShadowScreen.Counter is { } counter)
                    {
                        long deadline = ws[0].Follow?.GpuDeadline(ShadowScreen.AcquiredAt) ?? 0;
                        var result = route.ScoreUntil(counter, d, r, frame, ws[0].WasOver, tracking,
                            out var review, out var position, ws[0].Multi == null ? null : objects, deadline);
                        if (result is not double value)
                        {
                            ShadowScreen.InvalidateRegion();
                            // Missing data must stop correction without manufacturing a detector edge.
                            ws[0].Multi?.Update(null, ShadowScreen.AcquiredAt, r[2], r[3]);
                            ws[0].Observe(null);
                            continue;
                        }
                        if (regions) ShadowScreen.Scored(registration, r);
                        scores[det] = value;
                        if (tracking)
                        {
                            bool detected = d.Threshold is double threshold && value >= threshold;
                            ws[0].Multi?.Update(detected ? objects : null, ShadowScreen.AcquiredAt, r[2], r[3]);
                            ws[0].Observe(detected ? position : null, ShadowScreen.AcquiredAt, r[2], r[3]);
                        }
                        if (review != null) crops[det] = (review, ShadowScreen.AcquiredAt);
                        continue;
                    }
                    long beforeCapture = System.Diagnostics.Stopwatch.GetTimestamp();
                    var b = frame.Get(r, out long captured);
                    if (live)
                    {
                        var lane = registration.Lane!;
                        if (liveInfo!.Route == "dxgi")
                        {
                            Interlocked.Increment(ref lane.Dxgi);
                            captured = liveInfo.PresentQpc;
                        }
                        else { Interlocked.Increment(ref lane.Fallback); captured = beforeCapture; }
                    }
                    if (regions) ShadowScreen.Scored(registration, r);
                    bool measure = false, multi = false;
                    if (tracking)
                        foreach (var w in ws)
                            if (w.Det == det && w.Track != null) { measure = true; multi |= w.Multi != null; }
                    ColorTrack.Blob? blob;
                    lock (DetLock)
                    {
                        if (multi) objects.Clear();
                        double score = Score(d, b, measure, out blob, multi ? objects : null);
                        scores[det] = score;
                        if (measure && (d.Threshold == null || score < d.Threshold)) { blob = null; objects.Clear(); }
                    }
                    if (measure)
                    {
                        // GPU readback can stall. Age the prediction from acquisition.
                        long observed = dxgi && ShadowScreen.Owns(r) ? ShadowScreen.AcquiredAt : captured;
                        foreach (var w in ws)
                            if (w.Det == det)
                            {
                                w.Multi?.Update(objects, observed, r[2], r[3]);
                                w.Observe(blob, observed, r[2], r[3]);
                            }
                    }
                    crops[det] = (b, captured);
                }

                void ResetTrack(string det)
                {
                    ShadowScreen.InvalidateRegion();
                    if (asyncRead) ShadowScreen.Queue.Invalidate();
                    if (tracking)
                        foreach (var w in ws)
                            if (w.Det == det) { w.Multi?.Reset(); w.Observe(null); }
                }
            }
            catch (Exception ex)
            {
                frame.Dispose(); // release before error backoff
                foreach (var w in ws) { w.Multi?.Reset(); w.Observe(null); }
                AddEvent(new JsonObject { ["type"] = "error", ["error"] = ex.Message });
                if (dxgi) ShadowScreen.Dispose();
                Thread.Sleep(500);
                continue;
            }
            finally { if (dxgi) ShadowScreen.End(); }
            foreach (var w in ws)
            {
                if (w.Expires is DateTime e && now > e)
                {   // v1.7: a watch that ran out without firing says so (field: the target stopped short; nobody noticed)
                    lock (WatchLock) Unregister(x => ReferenceEquals(x, w));
                    double? thr0; lock (DetLock) thr0 = Dets.TryGetValue(w.Det, out var d0) ? d0.Threshold : null;
                    var ev0 = new JsonObject
                    {
                        ["type"] = "watch-expired", ["id"] = w.Id, ["det"] = w.Det, ["fires"] = w.FireCount,
                        ["maxScore"] = double.IsNaN(w.MaxScore) ? null : Math.Round(w.MaxScore, 4), ["threshold"] = thr0,
                    };
                    if (w.FireCount == 0)
                        ev0["hint"] = double.IsNaN(w.MaxScore) ? "the detector was never scored (anchor window missing?)"
                            : $"never reached the threshold (best {w.MaxScore:0.###} < {thr0:0.###}): the condition did not occur, or occurred outside the rect";
                    AddEvent(ev0);
                    continue;
                }
                if (!scores.TryGetValue(w.Det, out double v)) continue;
                if (double.IsNaN(w.MaxScore) || v > w.MaxScore) w.MaxScore = v;
                double? thr; bool fireRights; string state;
                lock (DetLock) { var d = Dets[w.Det]; thr = d.Threshold; fireRights = d.Fire; state = d.Schema == 1 || d.Armed ? "armed" : "calibrated"; }
                bool over = thr != null && v >= thr, wasOver = w.WasOver;
                w.WasOver = over;
                if (!over) continue;
                if (w.Edge && wasOver) continue;   // still the same appearance
                // A concurrent threshold edit cannot turn a score-only sample into a fire.
                if (!crops.ContainsKey(w.Det)) { w.WasOver = false; continue; }
                if ((now - w.Last).TotalMilliseconds < w.RefireMs) continue;
                if (w.RequireHwnd != 0 && NativeMethods.GetForegroundWindow().ToInt64() != w.RequireHwnd) continue;
                if (w.RequireFg != null && !DesktopOps.ForegroundInfo().Title.StartsWith(w.RequireFg, StringComparison.Ordinal)) continue;
                w.Last = now; w.FireCount++;
                var ev = new JsonObject { ["type"] = "fire", ["id"] = w.Id, ["det"] = w.Det, ["score"] = Math.Round(v, 4), ["threshold"] = thr };
                if (w.Shadow) ev["shadow"] = true;
                string? blocked = w.Acts ? Blocked(w.Owner, fireRights, state == "armed" || w.AllowCalibrated) : null;
                if (blocked != null) ev["blocked"] = blocked;
                else if (w.Acts)
                {
                    long gen;
                    lock (WatchLock)
                    {
                        // A clear or replacement may have raced this tick's capture.
                        if (!_watches.Contains(w)) continue;
                        // A follow-only watch must not cut a running plan (review high 3): no plan, no "plan" field.
                        gen = w.StartsPlan
                        ? StartPlan(w.Then, w.SettleMs, w.ReleaseHeld, w.RequireHwnd, "watch:" + w.Id,
                        w.Owner, w.RequireFg, crops[w.Det].Captured)
                        : -1;
                        }
                        ev["then"] = StepsJson(w.Then); ev["settleMs"] = w.SettleMs; ev["releasedHeld"] = w.ReleaseHeld;
                        if (gen >= 0) ev["plan"] = gen;
                }
                long seq = AddEvent(ev);
                string? cropPath = SaveCrop(seq, w, crops[w.Det].Image);
                string? framePath = w.SaveFrames ? SaveFrames(seq, w) : null;
                lock (DetLock)
                {
                    var d = Dets[w.Det];
                    d.LastFire = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
                    if (w.Shadow)
                    {
                        d.Shadow.Add(new ShadowFire { Seq = seq, At = d.LastFire, Score = Math.Round(v, 4), Crop = cropPath, Frame = framePath });
                        if (d.Shadow.Count > 50) d.Shadow.RemoveAt(0);
                    }
                    else if (blocked == null && w.Acts) d.Fires++;
                    try { SaveDets(); } catch { }
                }
                if (w.ExpectDet != null && blocked == null && w.Acts) StartOutcome(seq, w);
                Server.Log("watch-fire", $"id={w.Id} det={w.Det} score={v:0.####}{(w.Shadow ? " shadow" : "")}", blocked == null, blocked);
                if (w.Once) lock (WatchLock) Unregister(x => ReferenceEquals(x, w));
            }
            frame.Dispose();
            previousMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            lock (WatchLock)
            {
                if (Adaptive) Pacing.Update(_intervalMs, System.Diagnostics.Stopwatch.GetElapsedTime(processing).TotalMilliseconds,
                    ws.TrueForAll(w => w.Shadow) && _watches.TrueForAll(w => w.Shadow));
                _ticks++; _tickMsSum += previousMs; _tickMsMax = Math.Max(_tickMsMax, previousMs);
                foreach (var kv in scores) _lastScores[kv.Key] = kv.Value;
            }
        }
    }

    /// <summary>v1.7 expect: after an acting fire, watch the expected detector for withinMs; write an outcome event.</summary>
    private static void StartOutcome(long fireSeq, Watch w)
    {
        var t = new Thread(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double best = double.NaN; bool ok = false; long latency = 0;
            while (sw.ElapsedMilliseconds < w.ExpectWithinMs)
            {
                Thread.Sleep(Math.Max(15, _intervalMs));
                Detector e;
                lock (DetLock) { if (!Dets.TryGetValue(w.ExpectDet!, out e!)) break; }
                try
                {
                    var (s, _) = LiveScore(e, false);
                    if (s is double v)
                    {
                        if (double.IsNaN(best) || v > best) best = v;
                        if ((e.Threshold ?? w.ExpectMin) is double th && v >= th) { ok = true; latency = sw.ElapsedMilliseconds; break; }
                    }
                }
                catch { }
            }
            var ev = new JsonObject
            {
                ["type"] = "outcome", ["of"] = fireSeq, ["id"] = w.Id, ["det"] = w.Det, ["expect"] = w.ExpectDet,
                ["result"] = ok ? "confirmed" : "unconfirmed",
            };
            if (ok) ev["latencyMs"] = latency;
            bool provisional;
            lock (DetLock) provisional = Dets.TryGetValue(w.ExpectDet!, out var ed) && ed.Threshold == null;
            if (!ok)
            {
                ev["withinMs"] = w.ExpectWithinMs;
                ev["bestScore"] = double.IsNaN(best) ? null : Math.Round(best, 4);
            }
            if (provisional)
            {
                ev["provisional"] = true;
                if (ok) ev["next"] = $"the success state is on screen now: detector sample {w.ExpectDet} pos (3x), then neg in the other state, then calibrate {w.ExpectDet}";
                else
                {
                    // Trial lesson (h07-c3/c4): agents guessed the success color and the guess was wrong, so a real
                    // success stayed "unconfirmed". Show what the expect rect actually contains now.
                    try
                    {
                        Detector e2;
                        lock (DetLock) e2 = Dets[w.ExpectDet!];
                        if (Anchor.ScreenRect(e2.Rect, e2.Anchor) is { } sr)
                        {
                            var seen = new JsonArray();
                            foreach (var (hex, _, frac) in DesktopOps.ColorHistogram(sr[0], sr[1], sr[2], sr[3], 3))
                                seen.Add(new JsonObject { ["color"] = hex, ["frac"] = Math.Round(frac, 3) });
                            ev["seenColors"] = seen;
                        }
                    }
                    catch { }
                    ev["next"] = $"'{w.ExpectDet}' is a guess (provisional). If the app did succeed, its success color is probably wrong: compare seenColors with the detector, or run detector suggest on a frame of the success state, then redefine {w.ExpectDet}. Otherwise look at the frames of fire {fireSeq}.";
                }
            }
            else if (!ok)
                ev["next"] = $"look at the frames of fire {fireSeq} (events: type frames, of {fireSeq}); was the meaning wrong, or did the action need settling?";
            AddEvent(ev);
            lock (DetLock)
            {
                if (Dets.TryGetValue(w.Det, out var d)) { if (ok) d.Confirmed++; else d.Unconfirmed++; try { SaveDets(); } catch { } }
            }
        }) { IsBackground = true, Name = "outcome-" + fireSeq };
        t.Start();
    }

    /// <summary>Take watches off the armed list and mark them, so a correction they queued earlier is refused. Caller holds WatchLock.</summary>
    private static int Unregister(Predicate<Watch> match)
    {
        int n = 0;
        for (int i = _watches.Count - 1; i >= 0; i--)
            if (match(_watches[i]))
            {
                var w = _watches[i];
                w.Removed = true;
                if (w.Lane != null) Server.Log("follow-stats", w.Lane.Stats().ToJsonString(), true);
                _watches.RemoveAt(i);
                n++;
            }
        return n;
    }

    /// <summary>Input gate of a non-shadow follow, checked under the scheduler lock right before each move.
    /// It reads the detector that is current now (a redefinition replaces the object the watch was armed
    /// with), so rights match the fire path, which looks the detector up on every tick.</summary>
    internal static Func<string?> InputGate(Watch watch, Detector armedWith) => () =>
    {
        // No DetLock here: this runs under the scheduler lock.
        if (NativeMethods.GetForegroundWindow().ToInt64() != watch.RequireHwnd) return "WINDOW_NOT_FOREGROUND";
        if (watch.RequireFg != null && !DesktopOps.ForegroundInfo().Title.StartsWith(watch.RequireFg, StringComparison.Ordinal))
            return "WINDOW_NOT_FOREGROUND";
        var detector = armedWith.Current();
        if (detector.Removed) return "DETECTOR_REMOVED";
        if (watch.Lane != null && (detector != armedWith || !detector.Armed || detector.Anchor == null ||
            Anchor.Resolve(detector.Anchor)?.Hwnd != watch.RequireHwnd)) return "DETECTOR_CHANGED";
        return Blocked(watch.Owner, detector.Fire, detector.Schema == 1 || detector.Armed || watch.AllowCalibrated);
    };

    /// <summary>The same gates as direct input, checked at fire time (a watch may outlive the situation it was armed in).</summary>
    private static string? Blocked(string owner, bool fireRights, bool armedOrAllowed)
    {
        if (!fireRights) return "DETECTOR_NO_FIRE_RIGHTS";
        if (!armedOrAllowed) return "DETECTOR_NOT_ARMED";
        return RuntimeBlocked(owner);
    }

    private static string? RuntimeBlocked(string owner)
    {
        if (File.Exists(Server.StopPath)) return "AGENT_STOPPED";
        if (Server.LeaseHolderOtherThan(owner) is string holder) return "DESKTOP_LEASED:" + holder;
        if (DesktopOps.GetLockState().locked) return "DESKTOP_LOCKED";
        return null;
    }

    internal static string FiresDir => Path.Combine(Server.ShotsDir, "fires");
    private static string Safe(string s) => new(s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>The raw detector crop of every fire (PNG, small): what review turns into a sample.</summary>
    private static string? SaveCrop(long seq, Watch w, Bitmap? crop)
    {
        if (crop == null) return null;
        try
        {
            Directory.CreateDirectory(FiresDir);
            string p = Path.Combine(FiresDir, $"fire-{seq:D5}-{Safe(w.Id)}-crop.png");
            crop.Save(p, ImageFormat.Png);
            Prune();
            return p;
        }
        catch { return null; }
    }

    /// <summary>Keep the fires folder bounded (newest ~400 files: crops and frames of the last fires).</summary>
    private static void Prune()
    {
        try
        {
            var files = new DirectoryInfo(FiresDir).GetFiles("fire-*").OrderByDescending(f => f.Name).Skip(400).ToList();
            foreach (var f in files)
            {
                bool inShadow;
                lock (DetLock) inShadow = Dets.Values.Any(d => d.Shadow.Any(s => s.Crop == f.FullName || s.Frame == f.FullName));
                if (!inShadow) f.Delete();
            }
        }
        catch { }
    }

    private static string? SaveFrames(long seq, Watch w)
    {
        int[] r = w.FrameRect ?? ForegroundRect();
        string dir = FiresDir;
        string safe = Safe(w.Id);
        string first = Path.Combine(dir, $"fire-{seq:D5}-{safe}-0.jpg");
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
                    if (k == 0) AddEvent(new JsonObject { ["type"] = "frames", ["of"] = seq, ["first"] = res.Path, ["dir"] = dir, ["at"] = "0, 0.5 and 1.5 s after the fire" });
                }
                catch (Exception ex) { AddEvent(new JsonObject { ["type"] = "error", ["error"] = "save frames: " + ex.Message }); }
            }
        }) { IsBackground = true };
        t.Start();
        return first;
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
    internal static readonly ReflexEvents EventLog = new();
    internal static long NextSeq => EventLog.Next;
    public static long AddEvent(JsonObject ev) => EventLog.Publish(ev);
    public static JsonNode Events(long since) => EventLog.Read(new JsonObject { ["since"] = since }, false);

    // ================================================================ helpers
    internal static int[]? IntArr(JsonNode? n, int len)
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
