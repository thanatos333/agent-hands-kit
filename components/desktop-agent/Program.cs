using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopAgent;

internal static class Program
{
    /// <summary>A delta snapshot request (deltaSession, since, waitChangeMs) answered without the delta
    /// protocol (v:1 and a revision): the server ignored the options. Returns the reason, or null.</summary>
    internal static string? DeltaUnsupported(JsonObject req, JsonNode? response)
    {
        if ((string?)req["action"] != "snapshot") return null;
        if (!req.ContainsKey("deltaSession") && !req.ContainsKey("since") && !req.ContainsKey("waitChangeMs")) return null;
        var data = response?["data"] as JsonObject;
        int want = req["changes"] is JsonValue c && c.TryGetValue<bool>(out bool cl) && cl ? 2 : 1;
        if (data?["v"] is JsonValue v && v.TryGetValue<int>(out int version) && data["revision"] != null &&
            (version == want || (version == 2 && req["mirror"] is JsonValue)))
            return null;
        return $"the server ignored the delta snapshot options (it answered without v:{want} and revision)";
    }
    /// <summary>Product version (from the csproj &lt;Version&gt;), reported by `version` and `status`.</summary>
    public static readonly string Version =
        typeof(Program).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "unknown";

    [STAThread]
    private static int Main(string[] args)
    {
        NativeMethods.SetProcessDpiAwarenessContext(NativeMethods.DPI_PER_MONITOR_V2);

        if (args.Length >= 1 && args[0] == "serve")
        {
            // Hide our console window immediately, then detach from it:
            // the tray icon is the visible presence, not a console window.
            IntPtr con = NativeMethods.GetConsoleWindow();
            if (con != IntPtr.Zero) NativeMethods.ShowWindow(con, NativeMethods.SW_HIDE);
            NativeMethods.FreeConsole();
            return Server.Run();
        }

        // Client mode: when hosted by a GUI parent there may be no console;
        // attach to the parent's console if we don't have one.
        if (NativeMethods.GetConsoleWindow() == IntPtr.Zero &&
            NativeMethods.AttachConsole(NativeMethods.ATTACH_PARENT_PROCESS))
        {
            var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
            Console.SetOut(stdout);
            Console.SetError(stdout);
        }
        try
        {
            return RunClient(args).GetAwaiter().GetResult();
        }
        catch (AgentError ae)
        {   // v1.7: offline/client-side coded errors look like server ones (code, next)
            Console.WriteLine(new JsonObject
            {
                ["ok"] = false, ["error"] = ae.Message, ["code"] = ae.Code, ["hint"] = ae.Hint, ["detail"] = ae.Detail,
                ["next"] = ae.Hint ?? Capabilities.Error(ae.Code)?.Next,
            }.ToJsonString());
            return 1;
        }
        catch (Exception ex)
        {
            string cmd0 = args.Length > 0 ? args[0] : "";
            Console.WriteLine(new JsonObject { ["ok"] = false, ["error"] = ex.Message, ["next"] = $"capabilities --command \"{cmd0}\"   (usage)" }.ToJsonString());
            return 1;
        }
    }

    private static string ReadToken()
    {
        string p = Server.TokenPath;
        if (!File.Exists(p))
            throw new InvalidOperationException($"token file not found at {p} — is the desktop agent installed/running? (Start-ScheduledTask AronaDesktopAgent)");
        return File.ReadAllText(p).Trim();
    }

    internal static async Task<string> SendAsync(JsonObject req)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
        http.DefaultRequestHeaders.Add("X-Token", ReadToken());
        var content = new StringContent(req.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage resp;
        try
        {
            resp = await http.PostAsync($"http://127.0.0.1:{Server.Port}/cmd", content);
        }
        catch (HttpRequestException ex)
        {
            throw new AgentError("SERVER_UNREACHABLE", $"cannot reach the desktop agent server on 127.0.0.1:{Server.Port} ({ex.InnerException?.Message ?? ex.Message}). Start it with: Start-ScheduledTask -TaskName AronaDesktopAgent",
                null, new JsonObject { ["port"] = Server.Port });
        }
        return await resp.Content.ReadAsStringAsync();
    }

    /// <summary>Output format. Default (unchanged since v1.0): indented JSON, non-ASCII
    /// escaped as \uXXXX, so callers that decode stdout with a legacy code page keep
    /// working. v1.5 --compact (or DESKTOP_AGENT_COMPACT=1) is the token-saving mode:
    /// one line, and Japanese/quotes written as themselves in UTF-8 (an escaped
    /// character costs about six characters). The caller must read stdout as UTF-8.</summary>
    private static JsonSerializerOptions OutputOptions(bool compactSwitch)
    {
        bool compact = compactSwitch || Environment.GetEnvironmentVariable("DESKTOP_AGENT_COMPACT") == "1";
        var o = new JsonSerializerOptions { WriteIndented = !compact };
        if (compact)
        {
            o.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        }
        return o;
    }

    private static JsonArray IntArr(string csv, int n, string flag)
    {
        var parts = csv.Split(',').Select(s => int.Parse(s.Trim())).ToArray();
        if (parts.Length != n) throw new InvalidOperationException($"{flag} needs {n} comma-separated integers");
        var a = new JsonArray();
        foreach (int v in parts) a.Add(v);
        return a;
    }

    private sealed class ArgParser
    {
        private readonly Queue<string> _pos = new();
        private readonly Dictionary<string, string> _flags = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _switches = new(StringComparer.OrdinalIgnoreCase);
        public ArgParser(string[] args, int start)
        {
            int i = start;
            while (i < args.Length)
            {
                string a = args[i];
                if (a.StartsWith("--"))
                {
                    string name = a[2..];
                    int eq = name.IndexOf('=');
                    if (eq > 0) { _flags[name[..eq]] = name[(eq + 1)..]; i += 1; }   // v1.7: --args="--seed 3" keeps a value that starts with --
                    else if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) { _flags[name] = args[i + 1]; i += 2; }
                    else { _switches.Add(name); i += 1; }
                }
                else { _pos.Enqueue(a); i++; }
            }
        }
        public string Pos(int idx, string? fallback = null)
        {
            var arr = _pos.ToArray();
            return idx < arr.Length ? arr[idx] : fallback ?? throw new InvalidOperationException($"missing positional argument #{idx}");
        }
        public string Rest(int startIdx)
        {
            var arr = _pos.ToArray();
            if (arr.Length <= startIdx) throw new InvalidOperationException("missing text argument");
            return string.Join(" ", arr[startIdx..]);
        }
        public string? Flag(string name) => _flags.TryGetValue(name, out var v) ? v : null;
        public bool Switch(string name) => _switches.Contains(name);
        public int FlagInt(string name, int fallback) => _flags.TryGetValue(name, out var v) ? int.Parse(v) : fallback;
    }

    /// <summary>v1.7: global flags (--owner x, --hwnd n, --compact) may come before the command
    /// (field: "desktop-agent --owner trial windows" failed with "unknown command '--owner'").</summary>
    private static string[] HoistGlobalFlags(string[] args)
    {
        var lead = new List<string>();
        int i = 0;
        while (i < args.Length && args[i].StartsWith("--"))
        {
            string n = args[i][2..];
            string bare = n.Contains('=') ? n[..n.IndexOf('=')] : n;
            if (bare is "owner" or "hwnd" && !n.Contains('=') && i + 1 < args.Length) { lead.Add(args[i]); lead.Add(args[i + 1]); i += 2; }
            else if (bare is "owner" or "hwnd" or "compact") { lead.Add(args[i]); i += 1; }
            else break;
        }
        if (lead.Count == 0 || i >= args.Length) return args;
        return args[i..].Concat(lead).ToArray();
    }

    private static async Task<int> RunClient(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            PrintHelp();
            return 0;
        }
        // Preserve the phrase before any options can be discarded.
        if (string.Equals(args[0], "suggest-key", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length != 2) throw new AgentError("BAD_ARGUMENT", "suggest-key requires one quoted phrase");
            var chord = ShortcutSuggestion.Match(args[1]);
            var result = new JsonObject { ["matched"] = chord != null, ["chord"] = chord, ["sent"] = false };
            Console.WriteLine(new JsonObject { ["ok"] = true, ["data"] = result }.ToJsonString(OutputOptions(true)));
            return 0;
        }
        args = HoistGlobalFlags(args);
        if (args.Length == 0) { PrintHelp(); return 0; }
        string cmd = args[0].ToLowerInvariant();
        if (cmd == "capabilities")
        {   // v1.7: offline, generated from the code
            var cp = new ArgParser(args, 1);
            if (cp.Flag("markdown") is string md) { Console.WriteLine(Capabilities.Markdown(md)); return 0; }
            JsonObject data = cp.Flag("task") is string task ? Capabilities.ForTask(task)
                            : cp.Flag("code") is string code ? Capabilities.ForCode(code)
                            : cp.Flag("command") is string cn ? Capabilities.ForCommand(cn)
                            : Capabilities.All();
            Console.WriteLine(new JsonObject { ["ok"] = true, ["data"] = data }.ToJsonString(OutputOptions(cp.Switch("compact"))));
            return 0;
        }
        if (cmd is "version" or "--version")
        {
            // Offline: works even when the server is not running (doctor / manifest checks).
            Console.WriteLine(new JsonObject
            {
                ["ok"] = true,
                ["data"] = new JsonObject
                {
                    ["clientVersion"] = Version,
                    ["exe"] = Environment.ProcessPath,
                    ["baseDir"] = Server.BaseDir,
                    ["tokenPresent"] = File.Exists(Server.TokenPath),
                    ["logDir"] = Server.LogDir,
                    ["shotsDir"] = Server.ShotsDir,
                    ["port"] = Server.Port,
                },
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        var p = new ArgParser(args, 1);
        var req = new JsonObject();
        switch (cmd)
        {
            case "ping": req["action"] = "ping"; break;
            case "status": req["action"] = "status"; break;
            case "idle": req["action"] = "idle"; break;
            case "monitors": req["action"] = "monitors"; break;
            case "windows":
                req["action"] = "windows";
                if (p.Flag("process") is string wp) req["process"] = wp;
                if (p.Flag("title") is string wt) req["title"] = wt;
                break;
            case "stop-server": req["action"] = "stop-server"; break;
            case "screenshot":
            {
                req["action"] = "screenshot";
                if (p.Flag("window") is string w) req["window"] = w;
                if (p.Flag("client") is string scl) req["client"] = scl;   // v1.7: client area only (anchor coordinates)
                if (p.Flag("out") is string o) req["out"] = o;
                if (p.Flag("format") is string f) req["format"] = f;
                req["quality"] = p.FlagInt("quality", 85);
                if (p.Flag("scale") is string sc) req["scale"] = double.Parse(sc, System.Globalization.CultureInfo.InvariantCulture);
                if (p.Switch("inline")) req["inline"] = true;       // 1.7.1: Base64 image in data.image
                if (p.Switch("save")) req["save"] = true;
                if (p.Switch("changed")) req["changed"] = true;     // v1.5
                if (p.Flag("backend") is string be) req["backend"] = be;   // speed-adopt 1: gdi | dxgi-guarded
                if (p.Switch("after-change")) req["afterChange"] = true;
                if (p.Flag("dxgi-wait-ms") is string dw) req["dxgiWaitMs"] = int.Parse(dw);
                if (p.Switch("reset")) req["reset"] = true;
                if (p.Flag("tol") is string stol) req["tol"] = int.Parse(stol);
                if (p.Flag("min-pixels") is string smp) req["minPixels"] = int.Parse(smp);
                if (p.Flag("rect") is string r)
                {
                    var parts = r.Split(',').Select(int.Parse).ToArray();
                    if (parts.Length != 4) throw new InvalidOperationException("--rect needs x,y,w,h");
                    req["rect"] = new JsonArray(parts[0], parts[1], parts[2], parts[3]);
                }
                break;
            }
            case "snapshot":
            {
                req["action"] = "snapshot";
                if (p.Flag("window") is string w) req["window"] = w;
                else if (true) { try { req["window"] = p.Pos(0); } catch { /* foreground default */ } }
                req["depth"] = p.FlagInt("depth", p.Switch("full") ? 14 : 10);
                // --query/--role: a narrowed search (server default scan max 1000 unless --max is given).
                if (p.Flag("query") is string q) req["query"] = q;
                if (p.Flag("role") is string role) req["role"] = role;
                if (p.Flag("limit") is string lim) req["limit"] = int.Parse(lim);
                if (p.Flag("skip-unchanged") != null)
                    throw new AgentError("BAD_ARGUMENT", "--skip-unchanged takes no value; put the window first: snapshot <window> --skip-unchanged");
                if (p.Switch("skip-unchanged")) req["skipIfUnchanged"] = true;
                if (p.Flag("if-hash") is string ifHash) req["ifHash"] = ifHash;
                if (p.Flag("max") != null || p.Switch("full") || !(req.ContainsKey("query") || req.ContainsKey("role")))
                    req["max"] = p.FlagInt("max", p.Switch("full") ? 1000 : 300);
                req["diff"] = p.Switch("diff");
                string? delta = p.Flag("delta"), baseline = p.Flag("baseline");
                if (p.Switch("delta") || p.Switch("baseline") || (delta != null && baseline != null))
                    throw new AgentError("BAD_ARGUMENT", "use --delta SESSION or --baseline SESSION");
                if ((delta ?? baseline) is string session)
                {
                    req["deltaSession"] = session;
                    if (baseline != null) req["resetDelta"] = true;
                }
                if (p.Switch("since") || p.Switch("wait-change") ||
                    (delta == null && (p.Flag("since") != null || p.Flag("wait-change") != null)))
                    throw new AgentError("BAD_ARGUMENT", "use --delta SESSION [--since REVISION] [--wait-change MS]");
                if (p.Switch("changes")) req["changes"] = true;
                if (p.Switch("mirror")) req["mirror"] = true;
                if ((req.ContainsKey("changes") || req.ContainsKey("mirror")) && delta == null && baseline == null)
                    throw new AgentError("BAD_ARGUMENT", "--changes / --mirror need --delta SESSION");
                if (p.Flag("since") is string revision) req["since"] = long.Parse(revision);
                if (p.Flag("wait-change") is string waitMs) req["waitChangeMs"] = int.Parse(waitMs);
                if (p.Flag("region") is string rg)
                {
                    var parts = rg.Split(',').Select(int.Parse).ToArray();
                    if (parts.Length != 4) throw new InvalidOperationException("--region needs x,y,w,h");
                    req["region"] = new JsonArray(parts[0], parts[1], parts[2], parts[3]);
                }
                break;
            }
            case "links":
            {
                req["action"] = "links";
                if (p.Flag("window") is string lw) req["window"] = lw;
                else if (true) { try { req["window"] = p.Pos(0); } catch { /* foreground default */ } }
                if (p.Flag("max") is string lmax) req["max"] = int.Parse(lmax);
                if (p.Flag("contains") is string lcontains) req["contains"] = lcontains;
                if (p.Switch("refs")) req["storeRefs"] = true;
                if (p.Flag("ttl") is string lttl) req["ttlMs"] = int.Parse(lttl);
                break;
            }
            case "open-ref":
                req["action"] = "open-ref";
                req["ref"] = p.Pos(0);
                break;
            case "ref-put":
            {
                req["action"] = "ref-put";
                if (p.Flag("file") is string rpf) req["value"] = File.ReadAllText(rpf);
                else if (p.Flag("value") is string rpv) req["value"] = rpv;
                else throw new InvalidOperationException("ref-put needs --file <path> or --value <text>");
                if (p.Flag("name") is string rpn) req["name"] = rpn;
                if (p.Flag("label") is string rpl) req["label"] = rpl;
                if (p.Flag("kind") is string rpk) req["kind"] = rpk;
                if (p.Flag("ttl") is string rpt) req["ttlMs"] = int.Parse(rpt);
                break;
            }
            case "ref-list":
                req["action"] = "ref-list";
                if (p.Switch("all")) req["includeExpired"] = true;
                break;
            case "ref-get":
                req["action"] = "ref-get";
                req["ref"] = p.Pos(0);
                break;
            case "journal":
            {
                req["action"] = "journal";
                if (p.Flag("since") is string js) req["sinceSeq"] = long.Parse(js);
                if (p.Flag("for-action") is string ja) req["forAction"] = ja;
                if (p.Flag("operation") is string jo) req["operationId"] = jo;
                if (p.Flag("limit") is string jl) req["limit"] = int.Parse(jl);
                if (p.Switch("recovery")) req["recovery"] = true;
                break;
            }
            case "transaction":
            {
                req["action"] = "transaction";
                string tfile = p.Flag("file") ?? throw new InvalidOperationException("transaction needs --file <txn.json> (an object with operationId, operation, and optional preconditions/postconditions)");
                var tdoc = JsonNode.Parse(File.ReadAllText(tfile)) ?? throw new InvalidOperationException("transaction --file: empty JSON");
                if (tdoc is not JsonObject tobj) throw new InvalidOperationException("transaction --file: expected a JSON object");
                foreach (var kv in tobj)
                    if (kv.Key != "action") req[kv.Key] = kv.Value?.DeepClone();
                if (p.Flag("window") is string tw) req["window"] = tw;
                break;
            }
            case "verify":
            {
                req["action"] = "verify";
                string vfile = p.Flag("file") ?? throw new InvalidOperationException("verify needs --file <checks.json>");
                var vdoc = JsonNode.Parse(File.ReadAllText(vfile)) ?? throw new InvalidOperationException("verify --file: empty JSON");
                if (vdoc is JsonArray varr) req["checks"] = varr.DeepClone();
                else if (vdoc is JsonObject vobj && vobj["checks"] is JsonArray vchecks)
                {
                    req["checks"] = vchecks.DeepClone();
                    // A request object may also carry the journal
                    // context labels.
                    if (vobj["ctx"] is JsonObject vctx) req["ctx"] = vctx.DeepClone();
                }
                else throw new InvalidOperationException("verify --file: expected a checks array or an object with a 'checks' array");
                if (p.Flag("window") is string vw) req["window"] = vw;
                if (p.Flag("detail") is string vdetail) req["detail"] = vdetail;
                if (p.Flag("timeout") is string vtimeout) req["timeoutMs"] = int.Parse(vtimeout);
                break;
            }
            case "focus":
                req["action"] = "focus";
                req["window"] = p.Pos(0);
                if (p.Switch("strict") || p.Flag("strict") == "true") req["strict"] = true;
                break;
            case "close":
                req["action"] = "close";
                req["window"] = p.Pos(0);
                if (p.Flag("expect-process") is string cep) req["expectProcess"] = cep;
                if (p.Flag("expect-title") is string cet) req["expectTitle"] = cet;
                if (p.Flag("timeout") is string cto) req["timeoutMs"] = int.Parse(cto);
                break;
            case "pixel":
                req["action"] = "pixel";
                req["x"] = int.Parse(p.Pos(0));
                req["y"] = int.Parse(p.Pos(1));
                break;
            case "histogram":
            {
                req["action"] = "histogram";
                if (p.Flag("window") is string hw2) req["window"] = hw2;
                if (p.Flag("rect") is string hr)
                {
                    var parts = hr.Split(',').Select(int.Parse).ToArray();
                    if (parts.Length != 4) throw new InvalidOperationException("--rect needs x,y,w,h");
                    req["rect"] = new JsonArray(parts[0], parts[1], parts[2], parts[3]);
                }
                req["top"] = p.FlagInt("top", 8);
                break;
            }
            case "wait-stable":
            {
                req["action"] = "wait-stable";
                if (p.Flag("window") is string ws2) req["window"] = ws2;
                if (p.Flag("rect") is string wr)
                {
                    var parts = wr.Split(',').Select(int.Parse).ToArray();
                    if (parts.Length != 4) throw new InvalidOperationException("--rect needs x,y,w,h");
                    req["rect"] = new JsonArray(parts[0], parts[1], parts[2], parts[3]);
                }
                req["stableMs"] = p.FlagInt("stable", 300);
                req["timeoutMs"] = p.FlagInt("timeout", 5000);
                break;
            }
            case "find-image":
            {
                req["action"] = "find-image";
                string tplPath = p.Flag("file") ?? throw new InvalidOperationException("find-image needs --file <template.png>");
                req["templateBase64"] = Convert.ToBase64String(File.ReadAllBytes(tplPath));
                if (p.Flag("scales") is string factors)
                    req["scales"] = JsonSerializer.SerializeToNode(factors.Split(',').Select(x =>
                        double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray());
                if (p.Flag("region") is string fr)
                {
                    var parts = fr.Split(',').Select(int.Parse).ToArray();
                    if (parts.Length != 4) throw new InvalidOperationException("--region needs x,y,w,h");
                    req["rect"] = new JsonArray(parts[0], parts[1], parts[2], parts[3]);
                }
                if (p.Flag("window") is string fw) req["window"] = fw;
                if (p.Flag("threshold") is string th) req["threshold"] = double.Parse(th, System.Globalization.CultureInfo.InvariantCulture);
                break;
            }
            case "find-text":
            {
                req["action"] = "find-text";
                req["text"] = p.Rest(0);
                if (p.Flag("region") is string tr)
                {
                    var parts = tr.Split(',').Select(int.Parse).ToArray();
                    if (parts.Length != 4) throw new InvalidOperationException("--region needs x,y,w,h");
                    req["rect"] = new JsonArray(parts[0], parts[1], parts[2], parts[3]);
                }
                if (p.Flag("window") is string tw2) req["window"] = tw2;
                if (p.Flag("lang") is string lg) req["lang"] = lg;
                break;
            }
            case "lease":
            {
                string sub = p.Pos(0).ToLowerInvariant();
                if (sub == "acquire")
                {
                    req["action"] = "lease-acquire";
                    req["ttl"] = p.FlagInt("ttl", 300);
                }
                else if (sub == "release")
                {
                    req["action"] = "lease-release";
                    req["force"] = p.Switch("force");
                }
                else if (sub == "status") req["action"] = "lease-status";
                else throw new InvalidOperationException("lease needs 'acquire', 'release' or 'status'");
                break;
            }
            case "click":
            case "double_click":
            case "right_click":
            {
                req["action"] = "click";
                string button = cmd == "right_click" ? "right" : (p.Flag("button") ?? "left");
                int count = cmd == "double_click" ? 2 : p.FlagInt("count", 1);
                req["button"] = button;
                req["count"] = count;
                if (p.Flag("xy") is string xy)
                {
                    var parts = xy.Split(',').Select(int.Parse).ToArray();
                    req["x"] = parts[0]; req["y"] = parts[1];
                }
                else if (p.Flag("ixy") is string ixy)
                {
                    var parts = ixy.Split(',').Select(double.Parse).ToArray();
                    var img = (p.Flag("img") ?? throw new InvalidOperationException("--ixy needs --img WxH")).Split('x').Select(int.Parse).ToArray();
                    req["ix"] = parts[0]; req["iy"] = parts[1];
                    req["imgW"] = img[0]; req["imgH"] = img[1];
                }
                else if (p.Flag("anchor") is string anch && p.Flag("rel") is string rel)
                {
                    var parts = rel.Split(',').Select(int.Parse).ToArray();
                    if (parts.Length != 2) throw new InvalidOperationException("--rel needs dx,dy");
                    req["anchorWindow"] = anch; req["relX"] = parts[0]; req["relY"] = parts[1];
                }
                else req["element"] = p.Pos(0);
                break;
            }
            case "drag":
                req["action"] = "drag";
                req["x1"] = int.Parse(p.Pos(0)); req["y1"] = int.Parse(p.Pos(1));
                req["x2"] = int.Parse(p.Pos(2)); req["y2"] = int.Parse(p.Pos(3));
                if (p.Flag("button") is string b) req["button"] = b;
                break;
            case "scroll":
                req["action"] = "scroll";
                req["x"] = int.Parse(p.Pos(0)); req["y"] = int.Parse(p.Pos(1));
                req["delta"] = p.FlagInt("delta", -360);
                req["horizontal"] = p.Switch("horizontal");
                break;
            case "move":
                req["action"] = "move";
                req["x"] = int.Parse(p.Pos(0)); req["y"] = int.Parse(p.Pos(1));
                req["relative"] = p.Switch("rel");
                if (p.Flag("steps") != null) req["steps"] = p.FlagInt("steps", 1);
                if (p.Flag("interval-ms") != null) req["intervalMs"] = p.FlagInt("interval-ms", RelMove.DefaultIntervalMs);
                break;
            case "mouse-stream":
                req["action"] = "mouse-stream";
                req["dx"] = int.Parse(p.Pos(0)); req["dy"] = int.Parse(p.Pos(1));
                if (p.Flag("step") != null) req["step"] = p.FlagInt("step", MouseStream.DefaultStep);
                if (p.Flag("interval-ms") != null) req["intervalMs"] = p.FlagInt("interval-ms", MouseStream.DefaultIntervalMs);
                if (p.Flag("button") is string msb) req["button"] = msb;
                if (p.Flag("pre-ms") != null) req["preMs"] = p.FlagInt("pre-ms", MouseStream.DefaultPreMs);
                if (p.Flag("post-ms") != null) req["postMs"] = p.FlagInt("post-ms", MouseStream.DefaultPostMs);
                if (p.Switch("no-coalesce")) req["noCoalesce"] = true;
                break;
            case "path":
            {
                req["action"] = "path";
                var pts = new JsonArray();
                for (int i = 0; ; i++)
                {
                    string tok;
                    try { tok = p.Pos(i); } catch { break; }
                    var xy = tok.Split(',').Select(int.Parse).ToArray();
                    if (xy.Length is < 2 or > 3) throw new InvalidOperationException("path points must be x,y or x,y,pressure");
                    var pt = new JsonArray(xy[0], xy[1]);
                    if (xy.Length == 3) pt.Add(xy[2]);
                    pts.Add(pt);
                }
                if (pts.Count == 0) throw new InvalidOperationException("path needs at least one x,y point");
                req["points"] = pts;
                req["duration"] = p.FlagInt("duration", 500);
                // Pressure options turn the path into a pen stroke (server-side).
                if (p.Flag("profile") is string prof) req["pressureProfile"] = prof;
                if (p.Flag("peak") is string pk) req["peakPressure"] = int.Parse(pk);
                if (p.Flag("pressure") is string pr) req["pressure"] = int.Parse(pr);
                break;
            }
            case "pen-down":
                req["action"] = "pen-down";
                req["x"] = int.Parse(p.Pos(0)); req["y"] = int.Parse(p.Pos(1));
                req["pressure"] = p.FlagInt("pressure", 1024);
                break;
            case "pen-move":
                req["action"] = "pen-move";
                req["x"] = int.Parse(p.Pos(0)); req["y"] = int.Parse(p.Pos(1));
                req["pressure"] = p.FlagInt("pressure", 1024);
                break;
            case "pen-up":
                req["action"] = "pen-up";
                break;
            case "pen-stroke":
            {
                req["action"] = "pen-stroke";
                var pts = new JsonArray();
                for (int i = 0; ; i++)
                {
                    string tok;
                    try { tok = p.Pos(i); } catch { break; }
                    var xy = tok.Split(',').Select(int.Parse).ToArray();
                    if (xy.Length is < 2 or > 3) throw new InvalidOperationException("pen-stroke points must be x,y or x,y,pressure");
                    var pt = new JsonArray(xy[0], xy[1]);
                    if (xy.Length == 3) pt.Add(xy[2]);
                    pts.Add(pt);
                }
                if (pts.Count == 0) throw new InvalidOperationException("pen-stroke needs at least one x,y point");
                req["points"] = pts;
                req["duration"] = p.FlagInt("duration", 500);
                if (p.Flag("profile") is string prof) req["pressureProfile"] = prof;
                if (p.Flag("peak") is string pk) req["peakPressure"] = int.Parse(pk);
                if (p.Flag("pressure") is string pr) req["pressure"] = int.Parse(pr);
                break;
            }
            case "type":
                req["action"] = "type";
                req["text"] = p.Rest(0);
                break;
            case "key":
                req["action"] = "key";
                req["chord"] = p.Pos(0);
                break;
            case "keydown":
                req["action"] = "keydown";
                req["key"] = p.Pos(0);
                break;
            case "keyup":
                req["action"] = "keyup";
                req["key"] = p.Pos(0);
                break;
            case "hold":
                req["action"] = "hold";
                req["key"] = p.Pos(0);
                req["ms"] = int.Parse(p.Pos(1));
                break;
            case "raw":
            {
                req["action"] = "raw";
                string json = p.Flag("file") is string rf ? File.ReadAllText(rf) : p.Rest(0);
                req["events"] = JsonNode.Parse(json) ?? throw new InvalidOperationException("raw: invalid JSON events");
                break;
            }
            // ---------------------------------------------------- v1.6 reflexes
            case "detector":
            {
                string sub = p.Pos(0).ToLowerInvariant();
                req["action"] = "detector-" + sub;
                static JsonArray Rect(string v, string flag)
                {
                    var a = v.Split(',').Select(int.Parse).ToArray();
                    if (a.Length != 4) throw new InvalidOperationException($"--{flag} needs x,y,w,h");
                    return new JsonArray(a[0], a[1], a[2], a[3]);
                }
                switch (sub)
                {
                    case "add":
                        req["id"] = p.Pos(1);
                        req["kind"] = p.Flag("kind") ?? (p.Flag("recipe") is null ? "template" : null);
                        req["rect"] = Rect(p.Flag("rect") ?? throw new InvalidOperationException("detector add needs --rect x,y,w,h"), "rect");
                        foreach (var nm in new[] { "template", "lookalike" })
                        {
                            if (p.Flag(nm + "-rect") is string tr) req[nm + "Rect"] = Rect(tr, nm + "-rect");
                            else if (p.Flag(nm) is string tf) req[nm + "Base64"] = Convert.ToBase64String(File.ReadAllBytes(tf));
                        }
                        if (p.Flag("key-color") is string kc) req["keyColor"] = kc;
                        if (p.Flag("key-tol") is string kt) req["keyTol"] = int.Parse(kt);
                        if (p.Flag("color") is string cc) req["color"] = cc;
                        if (p.Flag("tol") is string ct) req["tol"] = int.Parse(ct);
                        // v1.7
                        if (p.Flag("meaning") is string mn) req["meaning"] = mn;
                        if (p.Flag("not-meaning") is string nmn) req["notMeaning"] = nmn;
                        if (p.Flag("anchor") is string an) req["anchor"] = an;
                        if (p.Flag("recipe") is string rc) req["recipe"] = rc;
                        if (p.Flag("min-margin") is string amm) req["minMargin"] = double.Parse(amm, System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case "show": case "status": case "verify": req["id"] = p.Pos(1); break;
                    case "arm":
                        req["id"] = p.Pos(1);
                        if (p.Switch("force")) req["force"] = true;
                        if (p.Flag("reason") is string ar) req["reason"] = ar;
                        break;
                    case "review":
                        req["id"] = p.Pos(1);
                        if (p.Flag("mark") is string mk) req["mark"] = mk;
                        if (p.Flag("all") is string al) req["all"] = al;
                        if (p.Flag("min-real") is string mr) req["minReal"] = int.Parse(mr);
                        break;
                    case "record":
                        req["name"] = p.Pos(1);
                        if (p.Flag("det") is string rd) req["det"] = rd;
                        if (p.Flag("anchor") is string ra) req["anchor"] = ra;
                        if (p.Flag("rect") is string rr) req["rect"] = Rect(rr, "rect");
                        if (p.Flag("every") is string re) req["everyMs"] = int.Parse(re.TrimEnd('m', 's'));
                        if (p.Flag("for") is string rf) req["forSec"] = int.Parse(rf.TrimEnd('s'));
                        break;
                    case "recordings": case "report": break;
                    case "suggest":
                        req["from"] = Path.GetFullPath(p.Flag("from") ?? throw new InvalidOperationException("detector suggest needs --from <png>"));
                        if (p.Flag("point") is string sp) req["point"] = sp;
                        if (p.Flag("origin") is string sor) req["origin"] = sor;
                        if (p.Flag("anchor") is string san) req["anchor"] = san;
                        break;
                    case "label":
                        req["name"] = p.Pos(1);
                        req["det"] = p.Flag("det") ?? throw new InvalidOperationException("detector label needs --det <id>");
                        if (p.Switch("apply")) req["apply"] = true;
                        if (p.Flag("pos") is string lp) req["pos"] = lp;
                        if (p.Flag("neg") is string ln) req["neg"] = ln;
                        if ((req["pos"] != null || req["neg"] != null)) req["apply"] = true;
                        break;
                    case "export":
                        req["id"] = p.Pos(1);
                        if (p.Flag("out") is string eo) req["out"] = Path.GetFullPath(eo);
                        break;
                    case "import":
                        req["file"] = Path.GetFullPath(p.Pos(1));
                        if (p.Flag("as") is string ias) req["as"] = ias;
                        if (p.Switch("replace")) req["replace"] = true;
                        break;
                    case "sample":
                        req["id"] = p.Pos(1); req["label"] = p.Pos(2);
                        if (p.Flag("file") is string sf) req["file"] = Path.GetFullPath(sf);
                        if (p.Switch("undo")) req["undo"] = true;   // v1.7: move the newest sample of that label aside
                        if (p.Flag("origin") is string so) req["origin"] = so;
                        break;
                    case "calibrate":
                        req["id"] = p.Pos(1);
                        if (p.Flag("min-margin") is string mm) req["minMargin"] = double.Parse(mm, System.Globalization.CultureInfo.InvariantCulture);
                        if (p.Flag("min-samples") is string ms) req["minSamples"] = int.Parse(ms);
                        break;
                    case "probe":
                    {
                        var ids = new JsonArray();
                        for (int i = 1; ; i++) { string? id = p.Pos(i, ""); if (string.IsNullOrEmpty(id)) break; ids.Add(id); }
                        if (ids.Count > 0) req["ids"] = ids;
                        break;
                    }
                    case "remove": req["id"] = p.Pos(1); break;
                    case "list": break;
                    default: throw new InvalidOperationException("detector add|sample|calibrate|probe|list|show|status|verify|review|arm|record|recordings|suggest|label|report|export|import|remove");
                }
                break;
            }
            case "watch":
            {
                req["action"] = "watch";
                string first = p.Pos(0, "");
                if (first == "clear") req["watches"] = new JsonArray();
                else
                {
                    string json = p.Flag("file") is string wf ? File.ReadAllText(wf) : p.Rest(0);
                    req["watches"] = JsonNode.Parse(json) ?? throw new InvalidOperationException("watch: invalid JSON");
                }
                if (p.Switch("add")) req["add"] = true;
                if (p.Flag("interval") is string wi) req["intervalMs"] = int.Parse(wi);
                break;
            }
            case "watch-status": req["action"] = "watch-status"; break;
            case "goal":
            {
                string sub = p.Pos(0, "").ToLowerInvariant();
                if (sub == "run")
                {
                    string goalPath = p.Flag("file") ?? throw new InvalidOperationException("goal run needs --file <json>");
                    if (JsonNode.Parse(File.ReadAllText(goalPath)) is not JsonObject goalBody)
                        throw new AgentError("BAD_ARGUMENT", "goal --file must contain one JSON object");
                    foreach (var kv in goalBody) req[kv.Key] = kv.Value?.DeepClone();
                    req["action"] = "goal-run";   // the file does not choose the action
                }
                else if (sub is "status" or "cancel")
                {
                    req["action"] = "goal-" + sub;
                    req["runId"] = p.Flag("id") ?? throw new InvalidOperationException($"goal {sub} needs --id <runId>");
                }
                else throw new InvalidOperationException("goal run|status|cancel");
                if (p.Flag("instance") is string goalInstance) req["instanceId"] = goalInstance;
                break;
            }
            case "events":
                req["action"] = "events";
                if (p.Switch("since") || p.Switch("wait-ms") || p.Switch("limit"))
                    throw new AgentError("BAD_ARGUMENT", "--since, --wait-ms and --limit need values");
                if (p.Flag("since") is string es) req["since"] = long.Parse(es);
                if (p.Flag("wait-ms") is string duration) req["waitMs"] = int.Parse(duration);
                if (p.Flag("limit") is string pageSize) req["limit"] = int.Parse(pageSize);
                break;
            case "guarded-plan":
            case "plan":
            {
                req["action"] = cmd;
                if (p.Switch("takeover-px") || (cmd == "plan" && p.Flag("takeover-px") != null))
                    throw new InvalidOperationException("use guarded-plan --takeover-px <pixels>");
                if (cmd == "guarded-plan") req["takeoverPx"] = p.FlagInt("takeover-px", 12);
                string json = p.Flag("file") is string stepsFile ? File.ReadAllText(stepsFile) : p.Rest(0);
                req["steps"] = JsonNode.Parse(json) ?? throw new InvalidOperationException("plan: invalid JSON steps");
                if (p.Switch("cancel")) req["cancel"] = true;
                break;
            }
            case "release-all":
                req["action"] = "release-all";
                if (p.Switch("clear-watches")) req["clearWatches"] = true;
                break;
            case "program":
                if (p.Flag("dry-run") != null) throw new InvalidOperationException("use --dry-run without a value");
                req["action"] = "program";
                req["program"] = JsonNode.Parse(p.Flag("file") is string graphFile ? File.ReadAllText(graphFile) : p.Rest(0));
                if (p.Switch("dry-run")) req["dryRun"] = true;
                break;
            case "sequence":
            {
                req["action"] = "sequence";
                string json = p.Flag("file") is string sf ? File.ReadAllText(sf) : p.Rest(0);
                req["steps"] = JsonNode.Parse(json) ?? throw new InvalidOperationException("sequence: invalid JSON steps");
                if (p.Switch("dry-run")) req["dryRun"] = true;
                if (p.Switch("no-receipt")) req["receipt"] = false;
                if (p.Switch("quiet")) req["quiet"] = true;
                if (p.Switch("inline")) req["inline"] = true;       // 1.7.1: receipt/failShot images inline
                break;
            }
            case "step":
            {
                // 1.7.1: steps -> settle -> shot in one request
                req["action"] = "step";
                string? sjson = p.Flag("file") is string stf ? File.ReadAllText(stf) : p.Pos(0, "");
                if (!string.IsNullOrWhiteSpace(sjson))
                    req["steps"] = JsonNode.Parse(sjson) ?? throw new InvalidOperationException("step: invalid JSON steps");
                var shotO = new JsonObject();
                if (p.Flag("client") is string stc) shotO["client"] = stc;
                if (p.Flag("window") is string stw) shotO["window"] = stw;
                if (p.Flag("rect") is string str) shotO["rect"] = IntArr(str, 4, "--rect");
                if (p.Flag("format") is string stfm) shotO["format"] = stfm;
                if (p.Flag("quality") is string stq) shotO["quality"] = int.Parse(stq);
                if (p.Flag("scale") is string stsc) shotO["scale"] = double.Parse(stsc, System.Globalization.CultureInfo.InvariantCulture);
                if (p.Switch("save")) shotO["save"] = true;
                if (p.Switch("no-inline")) { shotO["inline"] = false; shotO["save"] = true; }
                if (shotO.Count > 0) req["shot"] = shotO;
                if (p.Switch("no-settle")) req["settle"] = false;
                else if (p.Flag("settle-ms") is string ssm) req["settle"] = new JsonObject { ["ms"] = int.Parse(ssm) };
                else if (p.Flag("stable") != null || p.Flag("timeout") != null || p.Flag("settle-rect") != null)
                {
                    var so = new JsonObject();
                    if (p.Flag("stable") is string sst) so["stableMs"] = int.Parse(sst);
                    if (p.Flag("timeout") is string sto) so["timeoutMs"] = int.Parse(sto);
                    if (p.Flag("settle-rect") is string ssr) so["rect"] = IntArr(ssr, 4, "--settle-rect");
                    req["settle"] = so;
                }
                if (p.Switch("verbose")) req["verbose"] = true;
                break;
            }
            case "wait-for":
            {
                // v1.5: wait until a condition holds. Flags build the condition;
                // --cond '<json>' gives it directly (flags are merged into it).
                req["action"] = "wait-for";
                var cond = p.Flag("cond") is string cj ? (JsonNode.Parse(cj) as JsonObject ?? throw new InvalidOperationException("--cond must be a JSON object")) : new JsonObject();
                if (p.Flag("window-exists") is string we) cond["windowExists"] = we;
                if (p.Flag("window-gone") is string wg) cond["windowGone"] = wg;
                if (p.Flag("fg-title") is string ft) cond["window"] = ft;
                if (p.Flag("process") is string pr) cond["process"] = pr;
                if (p.Flag("uia-text") is string ut) cond["uiaText"] = ut;
                if (p.Flag("text") is string tx)
                {
                    cond["text"] = tx;
                    if (p.Flag("rect") is string tr) cond["textRect"] = IntArr(tr, 4, "--rect");
                    if (p.Flag("lang") is string tl) cond["textLang"] = tl;
                }
                if (p.Flag("pixel") is string px)
                {
                    // x,y,#RRGGBB[,tol]
                    var parts = px.Split(',');
                    if (parts.Length < 3) throw new InvalidOperationException("--pixel needs x,y,#RRGGBB[,tol]");
                    var arr = new JsonArray(int.Parse(parts[0]), int.Parse(parts[1]), parts[2]);
                    if (parts.Length >= 4) arr.Add(int.Parse(parts[3]));
                    cond["pixel"] = arr;
                }
                if (p.Switch("not")) cond = new JsonObject { ["not"] = cond };
                if (p.Switch("since") || (p.Flag("since") != null && p.Flag("any") == null))
                    throw new AgentError("BAD_ARGUMENT", "use --since N with event alternatives");
                if (p.Flag("since") is string cursor) req["since"] = long.Parse(cursor);
                if (p.Switch("any") || p.Switch("stable-ms") || p.Switch("wait-policy"))
                    throw new AgentError("BAD_ARGUMENT", "--any, --stable-ms and --wait-policy require values");
                // SPEC-3: --wait-policy signal [--stable-ms n] builds the
                // waitPolicy object for a single condition (not with --any).
                if (p.Flag("wait-policy") is string wpol)
                {
                    if (wpol != "signal") throw new AgentError("BAD_ARGUMENT", "--wait-policy must be 'signal'");
                    if (p.Flag("any") != null) throw new AgentError("BAD_ARGUMENT", "--wait-policy cannot be combined with --any");
                    var wpo = new JsonObject { ["mode"] = "signal" };
                    if (p.Flag("stable-ms") != null) wpo["stableMs"] = p.FlagInt("stable-ms", 0);
                    req["waitPolicy"] = wpo;
                }
                if (p.Flag("any") is string alternatives)
                {
                    if (cond.Count != 0 || p.Flag("cond") != null)
                        throw new AgentError("BAD_ARGUMENT", "use --any alone with a JSON array of conditions");
                    req["any"] = JsonNode.Parse(alternatives) as JsonArray ??
                        throw new AgentError("BAD_ARGUMENT", "--any requires a JSON array");
                    req["stableMs"] = p.FlagInt("stable-ms", 0);
                }
                else
                {
                    if (p.Flag("stable-ms") != null && p.Flag("wait-policy") == null)
                        throw new AgentError("BAD_ARGUMENT", "--stable-ms requires --any or --wait-policy signal");
                    req["cond"] = cond;
                }
                req["timeoutMs"] = p.FlagInt("timeout", 5000);
                if (p.Switch("no-fail-shot")) req["failShot"] = false;
                break;
            }
            case "look":
            {
                req["action"] = "look";
                if (p.Flag("window") is string lw) req["window"] = lw;
                if (p.Flag("rect") is string lr) req["rect"] = IntArr(lr, 4, "--rect");
                if (p.Switch("ocr")) req["ocr"] = true;
                if (p.Flag("lang") is string ll) req["lang"] = ll;
                req["elements"] = p.FlagInt("elements", 25);
                req["windows"] = p.FlagInt("windows", 8);
                req["maxLines"] = p.FlagInt("max-lines", 60);
                break;
            }
            case "setvalue":
                req["action"] = "setvalue";
                req["element"] = p.Pos(0);
                req["text"] = p.Rest(1);
                break;
            case "scrollintoview":
                req["action"] = "scrollintoview";
                req["element"] = p.Pos(0);
                break;
            case "launch":
                req["action"] = "launch";
                req["app"] = p.Pos(0);
                if (p.Flag("args") is string la) req["args"] = la;
                break;
            case "clipboard":
            {
                string sub = p.Pos(0).ToLowerInvariant();
                if (sub == "get") req["action"] = "clipboard-get";
                else if (sub == "set") { req["action"] = "clipboard-set"; req["text"] = p.Rest(1); }
                else throw new InvalidOperationException("clipboard needs 'get' or 'set'");
                break;
            }
            case "paste":
                req["action"] = "paste";
                if (p.Flag("ref") is string prf) req["ref"] = prf;
                else req["text"] = p.Flag("file") is string pf ? File.ReadAllText(pf) : p.Rest(0);
                if (p.Flag("verify") is string pv) req["verify"] = pv;
                if (p.Flag("fallback") is string pfb) req["fallback"] = pfb;
                if (p.Flag("settle-ms") is string psm) req["settleMs"] = int.Parse(psm);   // tuning: default 80, 0 = v1.3 behaviour
                break;
            default:
                Console.WriteLine(new JsonObject { ["ok"] = false, ["error"] = $"unknown command '{cmd}' (try: help)" }.ToJsonString());
                return 1;
        }

        // Global options for every command: --hwnd binds input to a window
        // (the server refuses when it is not in front), --owner names this
        // client for the focus lease (or set DESKTOP_AGENT_OWNER).
        if (p.Flag("hwnd") is string hwndFlag) req["hwnd"] = long.Parse(hwndFlag);
        string? ownerFlag = p.Flag("owner") ?? Environment.GetEnvironmentVariable("DESKTOP_AGENT_OWNER");
        if (ownerFlag != null) req["owner"] = ownerFlag;

        string raw = await SendAsync(req);
        // Pretty-print the server JSON for humans/agents reading stdout.
        try
        {
            var node = JsonNode.Parse(raw);
            bool ok = node?["ok"]?.GetValue<bool>() ?? false;
            // An older Windows agent or the macOS agent may answer a delta request with a plain
            // snapshot; never report that as a completed (waited) delta.
            if (ok && DeltaUnsupported(req, node) is string why)
            {
                Console.WriteLine(new JsonObject
                {
                    ["ok"] = false, ["error"] = "AgentError: " + why, ["code"] = "DELTA_NOT_SUPPORTED",
                    ["next"] = "update the desktop-agent server, or take a snapshot without --delta/--since/--wait-change",
                }.ToJsonString(OutputOptions(p.Switch("compact"))));
                return 1;
            }
            // 1.7.1: --image-out p decodes the inline image client-side into a file
            // and replaces the Base64 text with the path (keeps stdout small).
            if (p.Flag("image-out") is string imgOut && node?["data"] is JsonObject dobj)
            {
                var holder = dobj["image"] != null ? dobj : dobj["shot"] as JsonObject;
                if (holder?["image"]?.GetValue<string>() is string b64)
                {
                    string full = Path.GetFullPath(imgOut);
                    if (Path.GetDirectoryName(full) is string od) Directory.CreateDirectory(od);
                    File.WriteAllBytes(full, Convert.FromBase64String(b64));
                    holder.Remove("image");
                    holder["imageFile"] = full;
                }
            }
            Console.WriteLine(node?.ToJsonString(OutputOptions(p.Switch("compact"))));
            return ok ? 0 : 1;
        }
        catch
        {
            Console.WriteLine(raw);
            return 0;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
        desktop-agent — GUI operation agent for this PC (server resident in the interactive session)

        Usage: desktop-agent <command> [args]     (server: desktop-agent serve)

          version                                        client version and paths (works offline)
          capabilities [--task "words"] [--command name] [--code CODE] [--markdown commands|errors|warnings]
          suggest-key "next tab"                         offline Japanese/English shortcut suggestion, sends nothing
                     v1.7, offline: what this agent can do, generated from the code. --task
                     returns only the commands and recipes for what you want to do.
          ping | status | idle | monitors
          windows [--process name] [--title text]        visible top-level windows (filters: v1.4)
          wait-stable [--rect x,y,w,h | --window w] [--stable ms] [--timeout ms]
                     wait until the region stops changing (default 300 ms still,
                     5000 ms timeout -> code WAIT_TIMEOUT); use instead of fixed sleeps
          pixel x y                                      color of one screen point (#RRGGBB)
          histogram [--rect x,y,w,h | --window w] [--top n]
                     dominant colors of a region (cheap fill/state verification)
          find-image --file <template.png> [--region x,y,w,h | --window w] [--threshold 0.85] [--scales 1,1.25,1.5]
                     locate a UI element by its picture (for apps with shallow UIA)
          find-text <text> [--region x,y,w,h | --window w] [--lang ja-JP]
                     locate visible text via Windows OCR
          lease acquire [--ttl sec] | lease release [--force] | lease status
                     exclusive GUI lease: while held, other owners' input is refused.
                     Input also auto-holds a 20s lease per owner.
          look [--window w] [--rect x,y,w,h] [--ocr [--lang ja]] [--elements n] [--windows n]
                     TEXT-FIRST observation (v1.5): foreground window, other windows,
                     focused element, named controls (clickable ids), and with --ocr
                     the OCR'd lines of the window/rect. Try this before any screenshot.
          wait-for <condition> [--timeout ms] [--not] [--no-fail-shot] [--wait-policy signal [--stable-ms n]]
          wait-for --any '[{"windowExists":"Save"},{"windowExists":"Error"}]' [--stable-ms n] [--timeout ms]
                     Returns the first matching zero-based index in matched.
          wait-for --any '[{"event":{"type":"track-lost","id":"marker"}}]' [--since n] [--timeout ms]
                     Wait for an event without polling the screen. Use next as the next cursor.
                     wait until it holds (v1.5). condition flags (combine = all must hold):
                     --window-exists t | --window-gone t | --fg-title t | --process p |
                     --uia-text t | --text t [--rect x,y,w,h] [--lang ja] |
                     --pixel x,y,#RRGGBB[,tol] | --cond '<json>'. Timeout -> WAIT_TIMEOUT
                     with 'observed' and a small failShot image path.
          screenshot [--window <hwnd|title> | --client <process|title> | --rect x,y,w,h] [--out <path>]
                     [--format png|jpg] [--quality n] [--scale 0.5]
                     [--changed [--reset] [--tol n] [--min-pixels n]] [--inline [--save]] [--image-out p]
                     --changed (v1.5): only the box that changed since your last --changed
                     shot of the same scope; no change -> no image at all.
                     --inline (1.7.1): the image comes back Base64 in data.image (+mime,
                     imageBytes); no file unless --save. --image-out p writes it to p client-side.
          step ['<json steps>' | --file f.json] [--client s | --window w | --rect x,y,w,h]
                     [--settle-ms n | --stable ms --timeout ms [--settle-rect x,y,w,h] | --no-settle]
                     [--format jpg|png] [--quality n] [--scale s] [--save | --no-inline] [--image-out p]
                     (1.7.1) act -> settle -> capture in ONE request. Steps = sequence steps
                     (optional). Default settle: still for 200 ms, give up after 1000 ms
                     (not an error: settle.stable=false). Default shot: whole screen,
                     JPEG q80 at scale 0.5, inline Base64 in data.shot.image. For games
                     (always moving) use --settle-ms n or a static HUD --settle-rect.
          snapshot [window] [--depth n] [--max n] [--region x,y,w,h] [--diff | --delta SESSION | --baseline SESSION] [--full]
          links [window] [--max n] [--contains text] [--refs [--ttl ms]]
                     every hyperlink in the window with its URL and an element id (l1, l2, ...);
                     open one with click <id> — the element itself runs (Invoke), no coordinates; the standard way to open an item in a web list
                     --refs also stores each link server-side under a durable ref (r1, r2, ...) and omits the URLs from the reply;
                     open one later with open-ref <ref> (re-resolved by URL in the same window; survives re-renders and later links calls)
          open-ref <ref>                               open a link ref stored by links --refs
          ref-put --file f | --value t [--name n] [--label l] [--kind value|url|file] [--ttl ms]
                     store a long value (draft body, URL, file path) server-side under a short ref:
                     paste --ref enters it and verify checks can compare against it via "ref", so it is never re-typed
          ref-list [--all] | ref-get <ref>             list stored refs (names/kinds/labels only) | read one payload back
          journal [--since seq] [--for-action a] [--operation id] [--limit n]
                     the server's own record of operations and results (ok/pass/fail/unknown/error);
                     send an operation with operationId and a resend is refused (DUPLICATE_OPERATION)
                     once the journal shows it may have taken effect — the safe way to resume
                     UIA tree pruned to interactive elements, compact fields, stable IDs.
                     --diff returns only added/changed/removed vs the previous snapshot.
                     --delta SESSION starts full, then returns changes for this session and scope.
                     --baseline SESSION forces a new full result for that scope.
                     --delta supports --since REVISION (full on mismatch) and --wait-change MS (1..30000).
          focus <hwnd|title> [--strict]                  --strict: error FOCUS_FAILED unless it is in front
          close <hwnd|title> [--expect-process name] [--expect-title text] [--timeout ms]
                     close that window by WM_CLOSE (no keyboard, so no focus needed and
                     a focus change cannot redirect it). Unsaved-changes dialogs are
                     reported (code CLOSE_BLOCKED, detail.dialogs), never answered.
          click <elementId> | click --xy x,y [--button left|right|middle] [--count n]
          click --anchor <hwnd|title> --rel dx,dy        window-relative (negative = from right/bottom edge)
          double_click <elementId|--xy x,y>
          right_click  <elementId|--xy x,y>
          drag x1 y1 x2 y2 [--button b]
          scroll x y [--delta n] [--horizontal]
          move x y [--rel]                               absolute, or relative delta with --rel
          move dx dy --rel --steps n [--interval-ms ms]  relative move split into n parts sent
                     ms apart (default 10): smooth, even camera turns in games
          mouse-stream dx dy [--step n] [--interval-ms ms] [--button none|left|right|middle]
                     [--pre-ms ms] [--post-ms ms] [--no-coalesce]   (1.7.2) button down ->
                     relative deltas of <=step counts every interval -> button up, one action
          path x,y x,y [x,y ...] [--duration ms]         smooth timed cursor path
                     [--profile taper|taper-in|taper-out|constant] [--peak 0-1024]
                     [--pressure n]  with any pressure option (or x,y,pressure
                     points) the path is drawn with the virtual pen instead
          pen-down x y [--pressure 0-1024]               virtual pen: press at x,y
          pen-move x y [--pressure 0-1024]               move while down (pen-down first)
          pen-up                                         release the pen
          pen-stroke x,y [x,y,pressure ...] [--duration ms] [--profile name]
                     [--peak 0-1024]                     one pen stroke through the
                     points; per-point pressure wins over the profile
          type <text...>                                 Unicode text input
          key <chord>                                    e.g. ctrl+s, alt+tab, win+r
          keydown <key> | keyup <key>                    key = name, vk:0x41, or scan:0x1E
          hold <key> <ms>                                precise key hold (server-side timer)
          raw <json events> | raw --file f.json          raw SendInput events;
                     mouse events accept pixel "x"/"y" as well as normalized "dx"/"dy"
          program --file graph.json [--dry-run] [--hwnd n --owner name]
          sequence <json steps> | sequence --file f.json [--dry-run] [--no-receipt] [--inline]
                     A choose step executes only the first matching case. Bind input with --hwnd.
                     timed batch executed server-side;
                     step = {"do":"hold","key":"w","ms":800,"delay":100}
                     conditions (precond/expect) accept pixel / regionDominant keys;
                     {"do":"checkpoint","pixel":[x,y,"#RRGGBB",tol]} verifies state,
                     {"do":"checkpoint","regionChanged":[x,y,w,h]} verifies change
                     vs the sequence start; a receipt crop of the touched area is
                     attached to the result. --dry-run traces geometry, presses nothing.
                     v1.5: conditions also accept windowExists / windowGone / text
                     (OCR, textRect) / not; a step may carry "settle": ms (wait until
                     the screen is still). --quiet keeps totals and any choices.
                     A failure returns code + failShot (small image path).
                     --inline (1.7.1): receipt.image (JPEG) and failShotImage come back Base64.
          --- reflexes (v1.6/1.7): react in milliseconds while the model is still thinking ---
          Start with: capabilities --task "<what to react to>"; every detector response
          carries "state" and a literal "next" command (v1.7).
          detector add <id> --meaning "..." [--not-meaning "..."] [--anchor <process>]
                     --rect x,y,w,h [--recipe text-prompt|hud-indicator] [--kind template|color]
                     --anchor: rects are client-relative to that window and follow it (v1.7)
                     template: --template-rect x,y,w,h (captured now) | --template f.png
                     [--lookalike-rect r | --lookalike f.png] (score = match - lookalike)
                     [--key-color #RRGGBB [--key-tol 80]] (match on that text color)
                     color: --color #RRGGBB [--tol 24] (score = fraction of matching pixels)
          detector sample <id> pos|neg [--file img --origin x,y] [--undo]
                     store a labelled sample; default = capture the rect live now
          detector calibrate <id> [--min-margin 0.05] [--min-samples 3]
                     FIRE RIGHTS only if every positive beats every negative by the margin
          detector probe [id ...] | detector list | detector remove <id>
          detector show <id> | detector status <id>      card / where in the flow + next (v1.7)
          detector record <name> (--det id | [--anchor p] --rect r) [--every ms] [--for s]
          detector suggest --from png [--point x,y] [--origin x,y] [--anchor p]
          detector label <recording> --det id [--pos ranks --neg ranks]   contact sheet / import
          detector review <id> [--mark seq=real|false,...] [--all real|false]
                     shadow-trial fires; 0 false and 2+ real -> armed (v1.7)
          detector verify <id> | detector arm <id> --force --reason "..."
          detector report | detector export <id> --out f.zip | detector import f.zip [--as id]
          watch '<json array>' | watch --file f.json [--add] [--interval 15] | watch clear
                     each: {"det":id,"then":["b:80",{"key":"w","ms":300,"at":0}],
                     "settleMs":250,"releaseHeld":true,"ttlMs":2500,"once":true,
                     "requireFg":"title prefix","requireHwnd":n,"saveFrames":true}
                     on fire: release held keys + cancel the running plan, wait
                     settleMs, press 'then'. v1.7: needs an ARMED detector (shadow trial
                     passed) or "allowCalibrated":true; {"det":id,"shadow":true} is a
                     notify-only trial; "expect":{"det":id2,"withinMs":2000} turns each
                     fire into an outcome event (confirmed / unconfirmed).
          watch-status                                   armed watches, tick cost, last scores
          goal run --file f.json | goal status --id <runId> | goal cancel --id <runId> [--owner o] [--instance id]
                     (SPEC-1) one request: wait for the trigger detector, send the
                     recipe's single key once, confirm on the success detector,
                     clean up. v1 recipe: gym-enter-v1 (reflex-gym Enter).
          events [--since n] [--limit n] [--wait-ms n]    read a page, optionally waiting for new events
          plan '<json steps>' [--cancel]                 asynchronous timed keys (returns at once);
                     a newer plan or a firing watch supersedes it
          guarded-plan '<json steps>' --hwnd n [--takeover-px 12]  release on cursor movement or guard failure
          release-all [--clear-watches]                  release every key a plan holds
          setvalue <elementId> <text...>
          scrollintoview <elementId>
          launch <app> [--args "..."]   (args starting with --: --args="--seed 3")
          clipboard get | clipboard set <text...>
          paste <text...> | paste --file f.txt [--verify strict|lenient] [--fallback none|type]
                     set clipboard, verify readback, then Ctrl+V. On refusal the error
                     carries a "code" (PASTE_*) and nothing is pressed; --fallback type
                     types the same text instead. lenient also accepts an unreadable
                     or line-ending-only readback (a different text is still refused).
          stop-server

        All commands print JSON. Coordinates are physical pixels (see `monitors`).
        Element IDs are stable across snapshots of the same window while the
        element's identity is unchanged.
        Any option may be written --name=value (v1.7). --owner/--hwnd/--compact may
        also come before the command.
        Global options: --hwnd <n> binds input to that window (refused when it
        is not in front; on sequence it also guards every step), --owner <name>
        identifies this client for the focus lease (env: DESKTOP_AGENT_OWNER).
        """);
    }
}
