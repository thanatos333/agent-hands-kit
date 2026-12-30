using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Resident server: listens on 127.0.0.1 with token auth, executes
/// desktop commands, logs every action, hosts the tray icon.</summary>
internal static class Server
{
    public const int DefaultPort = 8791;
    /// <summary>v1.5: DESKTOP_AGENT_PORT / DESKTOP_AGENT_DIR let a second (test)
    /// instance run beside the installed one: its own port, token, logs and
    /// shots. Unset = the installed defaults (8791, ~\tools\desktop-agent).</summary>
    public static readonly int Port =
        int.TryParse(Environment.GetEnvironmentVariable("DESKTOP_AGENT_PORT"), out int envPort) && envPort is > 1024 and < 65536
            ? envPort : DefaultPort;
    public static readonly string BaseDir =
        Environment.GetEnvironmentVariable("DESKTOP_AGENT_DIR") is { Length: > 0 } envDir ? envDir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tools", "desktop-agent");
    public static string TokenPath => Path.Combine(BaseDir, "token.txt");
    public static string StopPath => Path.Combine(BaseDir, "STOP");
    public static string ShotsDir => Path.Combine(BaseDir, "shots");
    public static string LogDir => Path.Combine(BaseDir, "logs");
    public static string Token { get; private set; } = "";

    private static readonly SemaphoreSlim DesktopGate = new(1, 1);

    // ------------------------------------------------------------ focus lease
    /// <summary>One GUI "driver" at a time: a lease held by one owner blocks
    /// input actions from other owners until it expires or is released.
    /// Input actions auto-hold a short lease for their owner, so even clients
    /// that never call lease-acquire serialize against explicit holders and
    /// against each other. (Born from a 2026-11-25 collision: two scheduled
    /// outreach jobs and a manual drawing session drove the same desktop.)</summary>
    private sealed class LeaseState
    {
        public string Owner = "";
        public DateTime Expires;
        public bool Explicit;
    }
    private static LeaseState? _lease;
    private static readonly object LeaseLock = new();
    private static readonly TimeSpan AutoLeaseTtl = TimeSpan.FromSeconds(20);

    private static readonly HashSet<string> InputActions = new(StringComparer.Ordinal)
    {
        "click", "drag", "scroll", "move", "path", "key", "keydown", "keyup", "hold",
        "raw", "program", "sequence", "step", "type", "setvalue", "scrollintoview", "paste", "focus", "launch",
        "pen-down", "pen-move", "pen-up", "pen-stroke", "close", "mouse-stream", "open-ref", "transaction",
        "plan", "guarded-plan", "watch", "goal-run", "release-all",   // watches press keys later, so arming one is input too
    };
    /// <summary>Actions where a --hwnd binding is enforced (focus/launch are
    /// exempt: changing the foreground is their job; close is exempt because it
    /// names its target window explicitly and sends no keyboard/mouse input).</summary>
    private static readonly HashSet<string> HwndBindActions = new(StringComparer.Ordinal)
    {
        "click", "drag", "scroll", "move", "path", "key", "keydown", "keyup", "hold",
        "raw", "program", "sequence", "step", "type", "setvalue", "scrollintoview", "paste",
        "pen-down", "pen-move", "pen-up", "pen-stroke", "plan", "guarded-plan", "mouse-stream",
    };

    private static string CallerOwner(JsonObject req) => Opt(req, "owner") ?? "default";

    private static void LeaseGate(JsonObject req, string action)
    {
        if (!InputActions.Contains(action)) return;
        string owner = CallerOwner(req);
        lock (LeaseLock)
        {
            var now = DateTime.Now;
            if (_lease != null && _lease.Expires > now && _lease.Owner != owner)
                throw new AgentError("DESKTOP_LEASED",
                    $"desktop is leased by '{_lease.Owner}' for {(int)(_lease.Expires - now).TotalSeconds}s more; input '{action}' from '{owner}' refused (lease-acquire after it expires, or coordinate with the holder)",
                    "wait for the lease to expire (lease status), or pass the same --owner as the holder if it is you",
                    new JsonObject { ["holder"] = _lease.Owner, ["secondsLeft"] = (int)(_lease.Expires - now).TotalSeconds, ["you"] = owner });
            if (_lease == null || _lease.Owner == owner)
            {
                if (_lease?.Explicit == true && _lease.Owner == owner) { /* keep explicit lease as-is */ }
                else _lease = new LeaseState { Owner = owner, Expires = now + AutoLeaseTtl, Explicit = false };
            }
        }
    }

    /// <summary>SPEC-1: while a goal run is active, other input is refused
    /// (goal-run itself, goal-status, goal-cancel and release-all keep
    /// priority: a resend must be able to attach to the running run).</summary>
    private static void GoalGate(JsonObject req, string action)
    {
        if (!InputActions.Contains(action)) return;
        if (action is "goal-run" or "goal-status" or "goal-cancel" or "release-all") return;
        if (GoalRuns.AnyActive)
            throw new AgentError("GOAL_BUSY",
                "a goal run is active; other input is refused until it finishes",
                "goal-status shows the active run; goal-cancel stops it, release-all always works");
    }

    /// <summary>True while a synchronous desktop operation (program, step,
    /// sequence) holds the desktop gate: goal-run admission treats it as a
    /// competing operation. Probes by acquiring and releasing at once.</summary>
    internal static bool DesktopBusyProbe()
    {
        if (DesktopGate.Wait(0)) { DesktopGate.Release(); return false; }
        return true;
    }

    /// <summary>v1.6: for watches, which press keys long after they were armed: the holder of a live lease
    /// other than this owner, else null.</summary>
    public static string? LeaseHolderOtherThan(string owner)
    {
        lock (LeaseLock)
            return _lease != null && _lease.Expires > DateTime.Now && _lease.Owner != owner ? _lease.Owner : null;
    }

    private static void HwndBindGate(JsonObject req, string action)
    {
        if (!HwndBindActions.Contains(action)) return;
        if (req["hwnd"] == null) return;
        long want = req["hwnd"]!.GetValue<long>();
        long fg = NativeMethods.GetForegroundWindow().ToInt64();
        if (fg != want)
        {
            var (_, _, proc, title) = DesktopOps.ForegroundInfo();
            throw new AgentError("WINDOW_NOT_FOREGROUND",
                $"focus binding: foreground is hwnd {fg} ({proc} \"{title}\"), not the bound hwnd {want}; input '{action}' was NOT sent",
                $"run: focus {want} --strict, then retry the same command (to close a window use: close {want}, which needs no focus)",
                new JsonObject { ["bound"] = want, ["foreground"] = new JsonObject { ["hwnd"] = fg, ["process"] = proc, ["title"] = title } });
        }
    }
    private static Form? _trayForm;
    private static HttpListener? _listener;
    private static volatile bool _running;

    public static string LoadOrCreateToken()
    {
        Directory.CreateDirectory(BaseDir);
        if (File.Exists(TokenPath))
        {
            string t = File.ReadAllText(TokenPath).Trim();
            if (t.Length >= 16) { Token = t; return t; }
        }
        Token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        File.WriteAllText(TokenPath, Token);
        return Token;
    }

    public static void Log(string action, string detail, bool ok, string? error = null)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            var rec = new JsonObject
            {
                ["ts"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff"),
                ["action"] = action,
                ["detail"] = detail,
                ["ok"] = ok,
            };
            if (error != null) rec["error"] = error;
            File.AppendAllText(Path.Combine(LogDir, $"agent-{DateTime.Now:yyyyMMdd}.log"), rec.ToJsonString() + Environment.NewLine);
        }
        catch { /* logging must never break the agent */ }
    }

    public static int Run()
    {
        NativeMethods.timeBeginPeriod(1); // 1ms timer granularity for hold/sequence precision
        LatencyMode.DisableThrottling();  // opt-in (AHK_REFLEX_THROTTLE=0): keep full clock and the 1 ms timer under EcoQoS
        using var mutex = new Mutex(true, Port == DefaultPort ? "DesktopAgentServeMutex" : $"DesktopAgentServeMutex-{Port}", out bool createdNew);
        if (!createdNew)
        {
            Log("serve", "another instance is already running; exiting", false, "mutex held");
            return 2;
        }
        LoadOrCreateToken();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _running = true;
        Log("serve", $"started pid={Environment.ProcessId} session={System.Diagnostics.Process.GetCurrentProcess().SessionId}", true);

        var httpThread = new Thread(ListenLoop) { IsBackground = true, Name = "http" };
        httpThread.Start();

        // Tray icon on the main (STA) thread.
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        _trayForm = new Form { ShowInTaskbar = false, WindowState = FormWindowState.Minimized, Opacity = 0, Size = new System.Drawing.Size(1, 1) };
        var tray = BuildTray();
        Application.Run(_trayForm);
        tray.Dispose();
        _running = false;
        try { _listener.Stop(); } catch { }
        NativeMethods.timeEndPeriod(1);
        Log("serve", "stopped", true);
        return 0;
    }

    private static NotifyIcon BuildTray()
    {
        var menu = new ContextMenuStrip();
        var statusItem = new ToolStripMenuItem("状態を表示");
        statusItem.Click += (_, _) =>
        {
            var (locked, _) = DesktopOps.GetLockState();
            double idle = DesktopOps.GetIdleSeconds();
            ShowBalloon($"Desktop Agent 動作中\nロック: {(locked ? "あり（操作不可）" : "なし")} / 無操作: {idle:F0} 秒");
        };
        var stopItem = new ToolStripMenuItem("エージェントを停止");
        stopItem.Click += (_, _) => Shutdown();
        menu.Items.Add(statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(stopItem);

        var icon = new NotifyIcon
        {
            Icon = DrawAgentIcon(),
            Text = "Desktop Agent（GUI操作エージェント）動作中",
            ContextMenuStrip = menu,
            Visible = true,
        };
        icon.DoubleClick += (_, _) => ShowBalloon("Desktop Agent が動作中です。操作はすべてログに記録されます。");
        _trayIcon = icon;
        return icon;
    }

    private static NotifyIcon? _trayIcon;
    private static void ShowBalloon(string text)
    {
        try
        {
            _trayIcon?.ShowBalloonTip(3000, "Desktop Agent", text, ToolTipIcon.Info);
        }
        catch { }
    }

    private static System.Drawing.Icon DrawAgentIcon()
    {
        var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(System.Drawing.Color.Transparent);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0, 150, 220));
            g.FillEllipse(brush, 2, 2, 28, 28);
            using var pen = new System.Drawing.Pen(System.Drawing.Color.White, 3);
            g.DrawEllipse(pen, 9, 9, 14, 14);
        }
        IntPtr hIcon = bmp.GetHicon();
        var icon = System.Drawing.Icon.FromHandle(hIcon);
        return icon;
    }

    public static void Shutdown()
    {
        try { WatchOps.ReleaseAll(clearWatches: true); } catch { }   // v1.6: never leave a key held down
        _running = false;
        try { _listener?.Stop(); } catch { }
        if (_trayForm != null)
        {
            try { _trayForm.BeginInvoke(() => { _trayIcon!.Visible = false; Application.Exit(); }); } catch { }
        }
    }

    /// <summary>Run an action on the tray UI thread (STA) — needed for clipboard.</summary>
    public static T InvokeOnUiThread<T>(Func<T> f)
    {
        if (_trayForm == null) throw new InvalidOperationException("tray/UI thread is not running");
        object? result = null;
        Exception? error = null;
        _trayForm.Invoke(() =>
        {
            try { result = f(); } catch (Exception ex) { error = ex; }
        });
        if (error != null) throw error;
        return (T)result!;
    }

    private static void ListenLoop()
    {
        while (_running)
        {
            HttpListenerContext ctx;
            try { ctx = _listener!.GetContext(); }
            catch { break; }
            ThreadPool.QueueUserWorkItem(_ => Handle(ctx));
        }
    }

    private static void Handle(HttpListenerContext ctx)
    {
        string action = "";
        JsonObject? reqForLog = null;
        System.Diagnostics.Stopwatch? handleSw = null;
        try
        {
            string? token = ctx.Request.Headers["X-Token"];
            if (token == null || token != Token)
            {
                WriteJson(ctx, 401, new JsonObject { ["ok"] = false, ["error"] = "unauthorized: missing or bad token" });
                return;
            }
            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = reader.ReadToEnd();
            var req = JsonNode.Parse(body)?.AsObject() ?? new JsonObject();
            action = req["action"]?.GetValue<string>() ?? "";
            reqForLog = req;
            // Server-measured call duration for the journal (learning
            // context): the caller's own round-trip includes network
            // and queueing the server never sees, so the journal's
            // elapsedMs is measured here, from body-read to recorded.
            handleSw = System.Diagnostics.Stopwatch.StartNew();

            bool readOnly = action is "ping" or "status" or "idle";
            if (!readOnly && File.Exists(StopPath))
            {
                Log(action, "", false, "refused: STOP file present");
                WriteJson(ctx, 200, new JsonObject { ["ok"] = false, ["error"] = "agent is stopped (STOP file present). Remove the STOP file to resume." });
                return;
            }

            if (action is not ("ping" or "status" or "idle" or "stop-server" or "lease-acquire" or "lease-release" or "lease-status"))
            {
                LeaseGate(req, action);
                GoalGate(req, action);
                HwndBindGate(req, action);
            }

            // Phase 2 (journal): an operationId is an idempotency key. If
            // the journal already shows this operation may have taken
            // effect, it is NOT executed again — the caller gets the
            // prior entry back and decides from the recorded result.
            string? operationId = null;
            if (req["operationId"] != null)
            {
                if (req["operationId"] is not JsonValue opv || !opv.TryGetValue<string>(out operationId) ||
                    operationId.Length is 0 or > 64)
                    throw new AgentError("BAD_ARGUMENT", "operationId must be a string of 1..64 characters");
            }
            if (operationId != null && JournalOps.Tracks(action) &&
                JournalOps.FindBlocker(operationId) is { } prior)
                throw new AgentError("DUPLICATE_OPERATION",
                    $"operationId '{operationId}' already ran: seq {prior.Seq} at {prior.Ts}, action '{prior.Action}', result '{prior.Result}'; it was NOT executed again",
                    "journal --operation <id> shows the recorded result; use a new operationId only for a genuinely new operation",
                    JournalCore.ToJson(prior));

            JsonNode data;
            if (action is "ping" or "status" or "idle" or "stop-server")
            {
                data = DispatchMeta(action);
            }
            else if (action is "goal-run" or "goal-status" or "goal-cancel") data = GoalRuns.Handle(action, req);
            else if (action == "program") data = RunProgram(req);
            else if (action == "events" && (req.ContainsKey("waitMs") || req.ContainsKey("limit")))
            {
                data = ReadEvents(req, select:false);
            }
            else if (action == "wait-for" && req.ContainsKey("waitPolicy"))
            {
                // SPEC-3: a standalone signal wait also releases the desktop
                // between evaluations; the gate is taken per evaluation only.
                // (Checked before "any" so waitPolicy+any is refused, not run.)
                data = WaitForSignalStandalone(req);
            }
            else if (action == "wait-for" && req.ContainsKey("any"))
            {
                // Standalone observation releases the desktop between polls.
                data = WaitAny(req, standalone:true);
            }
            else
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                SnapshotWait? pending = null;
                if (action == "snapshot" && req.ContainsKey("waitChangeMs"))
                {
                    if (req["waitChangeMs"] is not JsonValue duration ||
                        !duration.TryGetValue<int>(out int ms) || ms is < 1 or > 30000)
                        throw new AgentError("BAD_ARGUMENT", "waitChangeMs must be 1..30000");
                    pending = new SnapshotWait(ms);
                }
                using var signal = pending != null && Environment.GetEnvironmentVariable("AHK_UIA_EVENTS") == "1"
                    ? new SnapshotSignal() : null;
                bool listening = false;
                while (true)
                {
                    DesktopGate.Wait();
                    try
                    {
                        if (pending != null && (!_running || File.Exists(StopPath)))
                            throw new InvalidOperationException("snapshot wait stopped");
                        data = DispatchDesktop(action, req, pending);
                    }
                    finally { DesktopGate.Release(); }
                    // Do not block other desktop commands between observations.
                    if (pending == null || pending.DelayMs == 0) break;
                    if (signal == null) Thread.Sleep(pending.DelayMs);
                    else
                    {
                        long before = pending.ElapsedMs;
                        if (!listening) { signal.Listen(pending.Window); listening = true; }
                        int remaining = pending.DelayMs - (int)(pending.ElapsedMs - before);
                        if (remaining > 0) signal.Wait(remaining);
                    }
                }
                sw.Stop();
                if (data is JsonObject dobj && !(action == "snapshot" && (req.ContainsKey("deltaSession") || dobj.ContainsKey("unchanged"))))
                {
                    if (!dobj.ContainsKey("elapsedMs")) dobj["elapsedMs"] = sw.ElapsedMilliseconds;
                    // Observation digest: every response says what is in front now,
                    // so callers need fewer separate observation round trips.
                    try
                    {
                        var (fh, _, fproc, ftitle) = DesktopOps.ForegroundInfo();
                        dobj["fg"] = new JsonObject { ["process"] = fproc, ["title"] = ftitle, ["hwnd"] = fh };
                    }
                    catch { }
                }
            }
            bool loggable = action is not ("ping" or "status");
            if (loggable) Log(action, Summarize(req), true);
            JournalOps.RecordSuccess(action, req, data, handleSw?.ElapsedMilliseconds);
            WriteJson(ctx, 200, new JsonObject { ["ok"] = true, ["data"] = data });
        }
        catch (Exception ex)
        {
            string detail = "";
            try { if (reqForLog != null) detail = Summarize(reqForLog); } catch { }
            if (action.Length > 0) Log(action, detail, false, ex is AgentError ae0 ? $"{ae0.Code}: {ex.Message}" : ex.Message);
            var err = new JsonObject { ["ok"] = false, ["error"] = ex.GetType().Name + ": " + ex.Message };
            if (ex is AgentError ae)
            {
                // v1.4: machine-readable failure (see AGENTS.md "error codes")
                err["code"] = ae.Code;
                if (ae.Hint != null) err["hint"] = ae.Hint;
                if (ae.Detail != null) err["detail"] = ae.Detail;
                // v1.7: every coded error carries a runnable next step (the site's own hint, else the catalogue's)
                err["next"] = ae.Hint ?? Capabilities.Error(ae.Code)?.Next ?? "capabilities --code " + ae.Code;
                err["see"] = "capabilities --code " + ae.Code;
            }
            else
            {
                // v1.7: uncoded errors (argument parsing, plain failures) still say where to look
                err["next"] = action.Length > 0 ? $"capabilities --command \"{action.Replace('-', ' ')}\"" : "capabilities";
            }
            JournalOps.RecordFailure(action, reqForLog, ex, handleSw?.ElapsedMilliseconds);
            try { WriteJson(ctx, 200, err); } catch { }
        }
    }

    private static string Summarize(JsonObject req)
    {
        var parts = new List<string>();
        foreach (var kv in req)
        {
            if (kv.Key == "action" || kv.Key == "text") continue;
            string v = kv.Value?.ToJsonString() ?? "";
            if (v.Length > 80) v = v[..80] + "…";
            parts.Add($"{kv.Key}={v}");
        }
        if (req.ContainsKey("text")) parts.Add($"text=<{req["text"]?.GetValue<string>().Length ?? 0} chars>");
        return string.Join(" ", parts);
    }

    private static JsonArray Features()
    {
        var features = new JsonArray();
        features.Add(GoalRuns.FeatureId);
        features.Add(WaitCore.FeatureId);
        features.Add(SnapshotQuery.FeatureId);
        features.Add(SnapshotQuery.ChangesFeatureId);
        features.Add("shot.dxgi-guarded.v1");
        return features;
    }

    private static JsonNode DispatchMeta(string action)
    {
        switch (action)
        {
            case "ping":
                return new JsonObject { ["pong"] = true };
            case "idle":
                return new JsonObject { ["idleSeconds"] = Math.Round(DesktopOps.GetIdleSeconds(), 1) };
            case "stop-server":
                Log("stop-server", "shutdown requested via client", true);
                var t = new Thread(() => { Thread.Sleep(300); Shutdown(); }) { IsBackground = true };
                t.Start();
                return new JsonObject { ["stopping"] = true };
            case "status":
            {
                var (locked, desk) = DesktopOps.GetLockState();
                return new JsonObject
                {
                    ["serverVersion"] = Program.Version,
                    ["baseDir"] = BaseDir,
                    ["logDir"] = LogDir,        // one JSON line per action, agent-YYYYMMDD.log
                    ["shotsDir"] = ShotsDir,    // screenshots and sequence receipts
                    // v1.4: input to an elevated (admin) window only works from an elevated server
                    ["elevated"] = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                                       .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator),
                    ["pid"] = Environment.ProcessId,
                    ["sessionId"] = System.Diagnostics.Process.GetCurrentProcess().SessionId,
                    ["user"] = Environment.UserName,
                    ["locked"] = locked,
                    ["inputDesktop"] = desk,
                    ["idleSeconds"] = Math.Round(DesktopOps.GetIdleSeconds(), 1),
                    ["stopFilePresent"] = File.Exists(StopPath),
                    ["snapshotCacheHwnd"] = UiaOps.CacheHwnd,
                    ["workingSetMB"] = Math.Round(System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576.0, 1),
                    ["privateMemoryMB"] = Math.Round(System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576.0, 1),
                    ["startedWithToken"] = true,
                    // Feature advertisement (empty = nothing advertised)
                    ["instanceId"] = GoalRuns.InstanceId,
                    ["features"] = Features(),
                };
            }
            default:
                throw new InvalidOperationException($"unknown action '{action}'");
        }
    }

    private static void EnsureUnlocked(string action)
    {
        // A single "locked" reading can be a transient secure-desktop flicker
        // (observed 2026-11-12: reported locked while the desktop was usable,
        // which stopped work needlessly). Re-check over ~1.6 s before refusing.
        string desk = "";
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var (locked, d) = DesktopOps.GetLockState();
            desk = d;
            if (!locked) return;
            if (attempt < 3) Thread.Sleep(400);
        }
        throw new InvalidOperationException($"desktop is locked or on the secure desktop (input desktop = {desk}, confirmed over 4 checks spanning ~1.6s); refusing '{action}'");
    }

    private static string Req(JsonObject req, string key) =>
        req[key]?.GetValue<string>() ?? throw new InvalidOperationException($"missing parameter '{key}'");

    private static string? Opt(JsonObject req, string key) => req[key]?.GetValue<string>();

    private static int OptInt(JsonObject req, string key, int fallback) =>
        req[key] != null ? req[key]!.GetValue<int>() : fallback;

    private static bool OptBool(JsonObject req, string key, bool fallback) =>
        req[key] != null ? req[key]!.GetValue<bool>() : fallback;

    /// <summary>Resolve the target region for observe commands:
    /// "rect" [x,y,w,h] wins, then "window" (selector), else the virtual screen.</summary>
    private static (int X, int Y, int W, int H) ResolveRegion(JsonObject req)
    {
        if (req["rect"] is JsonArray ra)
            return (ra[0]!.GetValue<int>(), ra[1]!.GetValue<int>(), ra[2]!.GetValue<int>(), ra[3]!.GetValue<int>());
        if (Opt(req, "client") is string csel)
        {   // v1.7: the client area of a window (anchor coordinates start at its top-left)
            var r = Anchor.Require(csel);
            return (r.X, r.Y, r.W, r.H);
        }
        if (Opt(req, "window") is string sel)
        {
            var win = DesktopOps.ResolveWindow(sel);
            if (win.Minimized) throw new InvalidOperationException($"window '{win.Title}' is minimized; focus it first");
            return (win.X, win.Y, win.Width, win.Height);
        }
        return DesktopOps.VirtualScreenRect();
    }

    /// <summary>Capture region of screenshot/step with its scope label:
    /// "rect" [x,y,w,h], "client", "window", else the whole virtual screen.</summary>
    private static (int X, int Y, int W, int H, string Scope) ResolveShotRegion(JsonObject req)
    {
        if (req["rect"] is JsonArray ra)
            return (ra[0]!.GetValue<int>(), ra[1]!.GetValue<int>(), ra[2]!.GetValue<int>(), ra[3]!.GetValue<int>(), "rect");
        if (Opt(req, "client") is string csel)
        {   // v1.7: client area only, so image pixels = client coordinates (what --anchor rects use)
            var r = Anchor.Require(csel);
            return (r.X, r.Y, r.W, r.H, "client:" + r.Hwnd);
        }
        if (Opt(req, "window") is string sel)
        {
            var win = DesktopOps.ResolveWindow(sel);
            if (win.Minimized) throw new InvalidOperationException($"window '{win.Title}' is minimized; focus it first");
            return (win.X, win.Y, win.Width, win.Height, "window:" + win.Title);
        }
        var (vx, vy, vw, vh) = DesktopOps.VirtualScreenRect();
        return (vx, vy, vw, vh, "full");
    }

    /// <summary>Waits until the region's exact hash has not changed for stableMs.
    /// Returns stable=false at the timeout instead of throwing (callers decide).</summary>
    private static (bool Stable, long WaitedMs, int Changes) WaitStableCore(int x, int y, int w, int h, int stableMs, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ulong last = RegionHash(x, y, w, h); long lastChange = 0; int changes = 0;
        while (sw.ElapsedMilliseconds - lastChange < stableMs)
        {
            if (sw.ElapsedMilliseconds > timeoutMs) return (false, sw.ElapsedMilliseconds, changes);
            Thread.Sleep(50);
            ulong h2 = RegionHash(x, y, w, h);
            if (h2 != last) { last = h2; lastChange = sw.ElapsedMilliseconds; changes++; }
        }
        return (true, sw.ElapsedMilliseconds, changes);
    }

    /// <summary>Puts an encoded image into a response: inline (Base64) when asked
    /// and small enough, otherwise as a saved file path (with a warning when an
    /// inline request had to fall back to a file).</summary>
    private static void AttachImage(JsonObject o, DesktopOps.ShotResult shot, bool inline, string ext)
    {
        if (shot.Path.Length > 0) o["path"] = shot.Path;
        byte[]? data = shot.Data;
        if (data == null && shot.Path.Length > 0 && (inline)) data = File.ReadAllBytes(shot.Path);
        if (data != null) o["bytes"] = data.Length;
        else if (shot.Path.Length > 0) o["bytes"] = new FileInfo(shot.Path).Length;
        if (!inline || data == null) return;
        if (data.Length > InlineImage.MaxBytes)
        {
            if (shot.Path.Length == 0)
            {
                string p = Path.Combine(ShotsDir, $"shot-{DateTime.Now:yyyyMMdd-HHmmss-fff}.{ext}");
                Directory.CreateDirectory(ShotsDir);
                File.WriteAllBytes(p, data);
                o["path"] = p;
            }
            o["warning"] = $"image is {data.Length} bytes, over the inline limit of {InlineImage.MaxBytes}; saved to 'path' instead (use a smaller scale or jpg)";
            return;
        }
        InlineImage.AddTo(o, data, shot.Format);
    }

    internal static JsonNode DispatchDesktop(string action, JsonObject req, SnapshotWait? snapshotWait = null)
    {
        switch (action)
        {
            case "lease-acquire":
            {
                string owner = CallerOwner(req);
                int ttl = Math.Clamp(OptInt(req, "ttl", 300), 5, 3600);
                lock (LeaseLock)
                {
                    var now = DateTime.Now;
                    // An explicit lease held by another owner blocks acquisition.
                    // An auto-lease (the 20s courtesy hold from a stray input) does
                    // NOT: a deliberate acquire preempts it — otherwise whoever
                    // clicked last would lock everyone else out (drill finding,
                    // 2026-11-26).
                    if (_lease != null && _lease.Expires > now && _lease.Owner != owner && _lease.Explicit)
                        return new JsonObject { ["acquired"] = false, ["heldBy"] = _lease.Owner, ["expiresInSec"] = (int)(_lease.Expires - now).TotalSeconds, ["explicit"] = _lease.Explicit };
                    _lease = new LeaseState { Owner = owner, Expires = now.AddSeconds(ttl), Explicit = true };
                    return new JsonObject { ["acquired"] = true, ["owner"] = owner, ["ttlSec"] = ttl };
                }
            }
            case "lease-release":
            {
                string owner = CallerOwner(req);
                lock (LeaseLock)
                {
                    if (_lease == null) return new JsonObject { ["released"] = false, ["reason"] = "no lease held" };
                    if (_lease.Owner != owner && !OptBool(req, "force", false))
                        return new JsonObject { ["released"] = false, ["reason"] = $"lease is held by '{_lease.Owner}'" };
                    _lease = null;
                    return new JsonObject { ["released"] = true };
                }
            }
            case "lease-status":
            {
                lock (LeaseLock)
                {
                    var now = DateTime.Now;
                    if (_lease == null || _lease.Expires <= now)
                        return new JsonObject { ["held"] = false };
                    return new JsonObject
                    {
                        ["held"] = true, ["owner"] = _lease.Owner,
                        ["expiresInSec"] = (int)(_lease.Expires - now).TotalSeconds,
                        ["explicit"] = _lease.Explicit,
                    };
                }
            }
            // ---------------------------------------------------- v1.6 reflexes (WatchOps.cs)
            case "detector-add": return WatchOps.Add(req);
            case "detector-remove": return WatchOps.Remove(Req(req, "id"));
            case "detector-list": return WatchOps.List();
            // ---------------------------------------------------- v1.7 detector lifecycle and guided flow
            case "detector-show": return WatchOps.Show(Req(req, "id"));
            case "detector-status": return WatchOps.StatusOf(Req(req, "id"));
            case "detector-verify": EnsureUnlocked(action); return WatchOps.Verify(Req(req, "id"));
            case "detector-arm":
                if (!OptBool(req, "force", false)) throw new AgentError("BAD_ARGUMENT", "a detector is armed by passing a shadow trial (detector review); detector arm needs --force --reason \"...\" (a human decision)");
                return WatchOps.ArmForce(Req(req, "id"), Opt(req, "reason") ?? "no reason given");
            case "detector-review": return DetectorTools.Review(req);
            case "detector-record": EnsureUnlocked(action); return DetectorTools.Record(req);
            case "detector-recordings": return DetectorTools.Recordings();
            case "detector-suggest": return DetectorTools.Suggest(req);
            case "detector-label": return DetectorTools.Label(req);
            case "detector-report": return DetectorTools.Report();
            case "detector-export": return DetectorTools.Export(req);
            case "detector-import": return DetectorTools.Import(req);
            case "detector-sample": EnsureUnlocked(action); return WatchOps.Sample(req);
            case "detector-calibrate": return WatchOps.Calibrate(req);
            case "detector-probe": EnsureUnlocked(action); return WatchOps.Probe(req);
            case "watch": return WatchOps.SetWatches(req, CallerOwner(req));
            case "watch-status": return WatchOps.Status();
            case "events":
                if (req.ContainsKey("waitMs"))
                    throw new AgentError("BAD_ARGUMENT", "waiting for events requires a standalone request");
                return ReadEvents(req, select:false);
            case "release-all": return WatchOps.ReleaseAll(OptBool(req, "clearWatches", false));
            case "guarded-plan":
            case "plan":
            {
                EnsureUnlocked(action);
                var steps = WatchOps.ParseSteps(req["steps"]);
                long guard = req["hwnd"] != null ? req["hwnd"]!.GetValue<long>() : 0;
                if (action == "plan" && req.ContainsKey("takeoverPx"))
                    throw new AgentError("BAD_ARGUMENT", "use guarded-plan for takeoverPx");
                long gen = action == "guarded-plan"
                    ? WatchOps.StartGuardedPlan(steps, guard, CallerOwner(req), OptInt(req, "takeoverPx", 12))
                    : WatchOps.StartPlan(steps, 0, OptBool(req, "cancel", false), guard, "plan", CallerOwner(req));
                return new JsonObject { ["plan"] = gen, ["steps"] = steps.Count, ["endsInMs"] = steps.Count == 0 ? 0 : steps.Max(x => x.At + x.Ms) };
            }
            case "pixel":
            {
                int px = Req2(req, "x"), py = Req2(req, "y");
                var (r, g, b) = DesktopOps.GetPixel(px, py);
                return new JsonObject { ["x"] = px, ["y"] = py, ["r"] = r, ["g"] = g, ["b"] = b, ["hex"] = DesktopOps.Hex(r, g, b) };
            }
            case "histogram":
            {
                var (hx, hy, hw, hh) = ResolveRegion(req);
                int top = Math.Clamp(OptInt(req, "top", 8), 1, 32);
                var arr = new JsonArray();
                foreach (var (hex, count, frac) in DesktopOps.ColorHistogram(hx, hy, hw, hh, top))
                    arr.Add(new JsonObject { ["color"] = hex, ["count"] = count, ["frac"] = Math.Round(frac, 4) });
                return new JsonObject { ["x"] = hx, ["y"] = hy, ["width"] = hw, ["height"] = hh, ["colors"] = arr };
            }
            case "find-image":
            {
                EnsureUnlocked(action);
                System.Drawing.Bitmap tpl;
                if (Opt(req, "templateBase64") is string b64)
                {
                    using var ms = new MemoryStream(Convert.FromBase64String(b64));
                    using var tmp = new System.Drawing.Bitmap(ms);
                    tpl = new System.Drawing.Bitmap(tmp);
                }
                else if (Opt(req, "templatePath") is string tp) tpl = new System.Drawing.Bitmap(tp);
                else throw new InvalidOperationException("find-image needs 'templateBase64' or 'templatePath'");
                using (tpl)
                {
                    var (fx, fy, fw, fh) = ResolveRegion(req);
                    double threshold = req["threshold"] != null ? req["threshold"]!.GetValue<double>() : 0.85;
                    double[]? scales = null;
                    if (req.ContainsKey("scales"))
                    {
                        if (req["scales"] is not JsonArray { Count: >= 1 and <= 8 } list ||
                            list.Any(s => s is not JsonValue n || !n.TryGetValue<double>(out _)))
                            throw new AgentError("BAD_ARGUMENT", "scales must be an array of 1..8 numbers");
                        scales = list.Select(s => s!.GetValue<double>()).ToArray();
                    }
                    var m = DesktopOps.FindTemplate(tpl, fx, fy, fw, fh, threshold, scales);
                    if (m == null) return new JsonObject { ["found"] = false, ["threshold"] = threshold };
                    return new JsonObject
                    {
                        ["found"] = true, ["x"] = m.X, ["y"] = m.Y, ["width"] = m.W, ["height"] = m.H,
                        ["centerX"] = m.X + m.W / 2, ["centerY"] = m.Y + m.H / 2, ["score"] = m.Score,
                    };
                }
            }
            case "find-text":
            {
                EnsureUnlocked(action);
                var (tx, ty, tw, th) = ResolveRegion(req);
                using var bmp = DesktopOps.CaptureBitmap(tx, ty, tw, th);
                var m = OcrOps.FindText(bmp, Req(req, "text"), Opt(req, "lang"));
                if (m == null) return new JsonObject { ["found"] = false };
                return new JsonObject
                {
                    ["found"] = true, ["x"] = tx + m.X, ["y"] = ty + m.Y, ["width"] = m.W, ["height"] = m.H,
                    ["centerX"] = tx + m.X + m.W / 2, ["centerY"] = ty + m.Y + m.H / 2, ["line"] = m.Line,
                };
            }
            case "monitors":
            {
                var arr = new JsonArray();
                foreach (var m in DesktopOps.GetMonitors()) arr.Add(JsonNode.Parse(JsonSerializer.Serialize(m)));
                return new JsonObject { ["monitors"] = arr };
            }
            case "wait-stable":
            {
                // v1.4: wait until a screen region stops changing (replaces fixed
                // sleeps after an action: app redraws, stabilizer tails, animations).
                var (wx, wy, ww, wh) = ResolveRegion(req);
                int stableMs = Math.Clamp(OptInt(req, "stableMs", 300), 50, 10000);
                int timeoutMs = Math.Clamp(OptInt(req, "timeoutMs", 5000), 100, 30000);
                var (stable, waitedMs, changes) = WaitStableCore(wx, wy, ww, wh, stableMs, timeoutMs);
                if (!stable)
                    throw new AgentError("WAIT_TIMEOUT", $"region {wx},{wy},{ww},{wh} kept changing for {timeoutMs} ms ({changes} changes)",
                        "something is animating there (cursor caret, video, progress); pick a smaller region or a longer --timeout",
                        new JsonObject { ["changes"] = changes, ["waitedMs"] = waitedMs });
                return new JsonObject { ["stable"] = true, ["waitedMs"] = waitedMs, ["changes"] = changes,
                                        ["x"] = wx, ["y"] = wy, ["width"] = ww, ["height"] = wh };
            }
            case "wait-for":
            {
                if (req.ContainsKey("any")) return WaitAny(req, standalone:false);
                // v1.5: wait until a condition holds (a dialog opened/closed, a text
                // appeared, a pixel turned a color...) instead of looking again and
                // again with screenshots. Same condition language as sequence expect.
                EnsureUnlocked(action);
                if (req["cond"] is not JsonObject cond || cond.Count == 0)
                    throw new AgentError("BAD_ARGUMENT", "wait-for needs a condition",
                        "e.g. wait-for --window-exists \"名前を付けて保存\" or --text \"保存しました\" or --cond '{\"pixel\":[x,y,\"#RRGGBB\"]}'");
                foreach (var kv in cond)
                    if (!ConditionKeys.Contains(kv.Key))
                        throw new AgentError("BAD_ARGUMENT", $"unknown condition key '{kv.Key}'", "keys: " + string.Join(", ", ConditionKeys));
                int timeoutMs = Math.Clamp(OptInt(req, "timeoutMs", 5000), 100, 60000);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (req.ContainsKey("waitPolicy"))
                {
                    // Reached only inside a gate-held context (e.g. a sequence
                    // step doing wait-for): exclusivity is the caller's.
                    var policy = ParseWaitPolicy(req["waitPolicy"], req, "timeoutMs", 5000, out timeoutMs);
                    if (WaitForCondition(cond, timeoutMs, policy, standalone: false, out string sObs, out var sStats))
                        return new JsonObject { ["met"] = true, ["waitedMs"] = sw.ElapsedMilliseconds, ["observed"] = sObs.Trim(), ["waitStats"] = sStats };
                    var sDetail = new JsonObject { ["waitedMs"] = sw.ElapsedMilliseconds, ["observed"] = sObs.Trim(), ["waitStats"] = sStats };
                    if (OptBool(req, "failShot", true) && ObserveOps.FailShot(ShotsDir, CondRect(cond)) is string sfp) sDetail["failShot"] = sfp;
                    throw new AgentError("WAIT_TIMEOUT", $"condition not met within {timeoutMs} ms: {cond.ToJsonString()}",
                        "look at 'observed' first; open failShot only if that is not enough", sDetail);
                }
                if (WaitForCondition(cond, timeoutMs, out string obs))
                    return new JsonObject { ["met"] = true, ["waitedMs"] = sw.ElapsedMilliseconds, ["observed"] = obs.Trim() };
                var detail = new JsonObject { ["waitedMs"] = sw.ElapsedMilliseconds, ["observed"] = obs.Trim() };
                if (OptBool(req, "failShot", true) && ObserveOps.FailShot(ShotsDir, CondRect(cond)) is string fp) detail["failShot"] = fp;
                throw new AgentError("WAIT_TIMEOUT", $"condition not met within {timeoutMs} ms: {cond.ToJsonString()}",
                    "look at 'observed' first; open failShot only if that is not enough", detail);
            }
            case "look":
            {
                // v1.5: text-first observation in one call -- what is in front, what
                // else is open, what has focus, the named controls (UIA), and
                // optionally the OCR text of a region. Use before any screenshot.
                EnsureUnlocked(action);
                var (fh, fpid, fproc, ftitle) = DesktopOps.ForegroundInfo();
                var data = new JsonObject();
                var fgo = new JsonObject { ["hwnd"] = fh, ["process"] = fproc, ["title"] = ftitle };
                if (fh != 0 && NativeMethods.GetWindowRect(new IntPtr(fh), out var frc))
                    fgo["r"] = new JsonArray(frc.Left, frc.Top, frc.Width, frc.Height);
                data["fg"] = fgo;
                int maxWin = Math.Clamp(OptInt(req, "windows", 8), 0, 50);
                if (maxWin > 0)
                {
                    var wl = new JsonArray();
                    foreach (var w in DesktopOps.GetWindows(includeCloaked: false).Where(w => w.Hwnd != fh).Take(maxWin))
                        wl.Add(w.Minimized ? $"[{w.Hwnd}] {w.ProcessName}: {w.Title} (min)" : $"[{w.Hwnd}] {w.ProcessName}: {w.Title}");
                    data["others"] = wl;
                }
                if (ObserveOps.FocusedInfo() is { } foc) data["focus"] = JsonNode.Parse(JsonSerializer.Serialize(foc));

                IntPtr target = Opt(req, "window") is string lsel ? new IntPtr(DesktopOps.ResolveWindow(lsel).Hwnd) : new IntPtr(fh);
                int maxEl = Math.Clamp(OptInt(req, "elements", 25), 0, 300);
                int[]? region = req["rect"] is JsonArray lra && lra.Count == 4 ? lra.Select(v => v!.GetValue<int>()).ToArray() : null;
                if (maxEl > 0 && target != IntPtr.Zero)
                {
                    try
                    {
                        // Ask for more than we show: unnamed elements are dropped below.
                        var snap = UiaOps.Snapshot(target, 10, Math.Min(300, maxEl * 4), region, false);
                        var els = new JsonArray(); int named = 0;
                        foreach (var e in snap.Elements)
                        {
                            string n = e.TryGetValue("n", out var nv) ? nv?.ToString() ?? "" : "";
                            if (n.Length == 0) continue;
                            if (++named > maxEl) break;
                            string t = e.TryGetValue("t", out var tv) ? tv?.ToString() ?? "" : "";
                            string line = $"{e["id"]} {t} \"{(n.Length > 60 ? n[..60] + "…" : n)}\"";
                            if (e.TryGetValue("val", out var vv) && vv?.ToString() is { Length: > 0 } vs) line += $" = \"{(vs.Length > 40 ? vs[..40] + "…" : vs)}\"";
                            if (e.ContainsKey("off")) line += " (offscreen)";
                            if (e.ContainsKey("en")) line += " (disabled)";
                            els.Add(line);
                        }
                        data["elements"] = els;
                        data["elementsTotal"] = snap.Elements.Count;
                        if (named == 0)
                            data["hint"] = "UI Automation sees no named controls here (custom-drawn UI): use look --ocr, pixel/histogram, or a region screenshot";
                    }
                    catch (Exception ex) { data["elementsError"] = ex.Message; }
                }
                if (OptBool(req, "ocr", false))
                {
                    int ox, oy, ow, oh;
                    if (region != null) (ox, oy, ow, oh) = (region[0], region[1], region[2], region[3]);
                    else if (target != IntPtr.Zero && NativeMethods.GetWindowRect(target, out var orc) && orc.Width > 0) (ox, oy, ow, oh) = (orc.Left, orc.Top, orc.Width, orc.Height);
                    else (ox, oy, ow, oh) = DesktopOps.VirtualScreenRect();
                    var (vx, vy, vw, vh) = DesktopOps.VirtualScreenRect();
                    int cx0 = Math.Max(ox, vx), cy0 = Math.Max(oy, vy), cx1 = Math.Min(ox + ow, vx + vw), cy1 = Math.Min(oy + oh, vy + vh);
                    using var bmp = DesktopOps.CaptureBitmap(cx0, cy0, cx1 - cx0, cy1 - cy0);
                    int maxLines = Math.Clamp(OptInt(req, "maxLines", 60), 1, 400);
                    var lines = OcrOps.ReadLines(bmp, Opt(req, "lang"));
                    var ol = new JsonArray();
                    foreach (var l in lines.Take(maxLines)) ol.Add($"{cx0 + l.X},{cy0 + l.Y} {l.Line}");
                    data["ocr"] = ol;
                    data["ocrRect"] = new JsonArray(cx0, cy0, cx1 - cx0, cy1 - cy0);
                    if (lines.Count > maxLines) data["ocrTruncated"] = lines.Count;
                }
                return data;
            }
            case "windows":
            {
                var arr = new JsonArray();
                string? fp = Opt(req, "process"), ft = Opt(req, "title");   // v1.4 filters
                foreach (var w in DesktopOps.GetWindows())
                {
                    if (fp != null && !string.Equals(w.ProcessName, fp, StringComparison.OrdinalIgnoreCase)) continue;
                    if (ft != null && !w.Title.Contains(ft, StringComparison.OrdinalIgnoreCase)) continue;
                    arr.Add(new JsonObject
                    {
                        ["hwnd"] = w.Hwnd, ["title"] = w.Title, ["className"] = w.ClassName,
                        ["pid"] = w.Pid, ["process"] = w.ProcessName,
                        ["x"] = w.X, ["y"] = w.Y, ["width"] = w.Width, ["height"] = w.Height,
                        ["minimized"] = w.Minimized, ["foreground"] = w.Foreground, ["cloaked"] = w.Cloaked,
                        // v1.7: the client area in screen pixels (what --anchor rects are relative to)
                        ["client"] = Anchor.ClientRect(w.Hwnd) is { } cr ? new JsonArray(cr.X, cr.Y, cr.W, cr.H) : null,
                    });
                }
                return new JsonObject { ["windows"] = arr };
            }
            case "screenshot":
            {
                EnsureUnlocked(action);
                var (x, y, w, h, scope) = ResolveShotRegion(req);
                if (OptBool(req, "sharedFrame", false))
                    return SharedFrame.Capture(x, y, w, h, req["hwnd"]?.GetValue<long>() ?? 0);
                // 1.7.1: inline=true returns the image as Base64 in data.image
                // (no file unless save=true), so a remote caller needs no second fetch.
                bool inline = OptBool(req, "inline", false);
                bool save = OptBool(req, "save", !inline);
                if (!inline && !save) throw new AgentError("BAD_ARGUMENT", "inline=false and save=false: nothing would be returned", "drop save=false, or add inline=true");
                string format = Opt(req, "format") ?? "png";
                int quality = OptInt(req, "quality", 85);
                double scale = req["scale"] != null ? req["scale"]!.GetValue<double>() : 1.0;
                if (scale <= 0 || scale > 1) throw new InvalidOperationException("scale must be in (0, 1]");
                if (OptBool(req, "changed", false))
                {
                    // v1.5: return only what changed since this caller's last
                    // --changed shot of the same scope. No change = no image at all.
                    string key = $"{CallerOwner(req)}|{scope}|{x},{y},{w},{h}";
                    int tol = Math.Clamp(OptInt(req, "tol", 24), 0, 255);
                    int minPx = Math.Max(1, OptInt(req, "minPixels", 24));
                    int pad = Math.Clamp(OptInt(req, "pad", 8), 0, 200);
                    using var cur = DesktopOps.CaptureBitmap(x, y, w, h);
                    var ch = ObserveOps.Compare(key, cur, x, y, tol, minPx, OptBool(req, "reset", false));
                    var res = new JsonObject { ["scope"] = scope, ["baseline"] = ch.Baseline, ["changed"] = ch.Changed };
                    if (!ch.Changed)
                    {
                        res["changedPixels"] = ch.ChangedPixels;
                        res["note"] = "nothing changed since the last --changed shot; no image written";
                        return res;
                    }
                    var crop = new System.Drawing.Rectangle(ch.X - x - pad, ch.Y - y - pad, ch.W + 2 * pad, ch.H + 2 * pad);
                    var cshot = ObserveOps.Save(cur, crop, ShotsDir, ch.Baseline ? "shot" : "changed", format is "jpg" or "jpeg" ? "jpg" : "png", quality, scale);
                    crop.Intersect(new System.Drawing.Rectangle(0, 0, w, h));
                    AttachImage(res, cshot, inline, cshot.Format);
                    res["x"] = x + crop.X; res["y"] = y + crop.Y;
                    res["srcWidth"] = crop.Width; res["srcHeight"] = crop.Height;
                    res["width"] = cshot.Width; res["height"] = cshot.Height;
                    if (!ch.Baseline)
                    {
                        res["changedPixels"] = ch.ChangedPixels;
                        res["changedFrac"] = Math.Round(ch.ChangedFrac, 5);
                        res["areaFrac"] = Math.Round(crop.Width * (double)crop.Height / (w * (double)h), 4);
                    }
                    return res;
                }
                // Speed-adopt item 1: backend=dxgi-guarded (or AHK_SHOT_BACKEND) takes the guarded DXGI
                // route; any doubt falls back to GDI and captureInfo says why. Default stays gdi.
                string backend;
                try { backend = FreshGuard.ParseBackend(Opt(req, "backend"), Environment.GetEnvironmentVariable("AHK_SHOT_BACKEND")); }
                catch (ArgumentException ex) { throw new AgentError("BAD_ARGUMENT", ex.Message); }
                GuardedCapture.Outcome? guarded = backend == "dxgi-guarded"
                    ? GuardedCapture.Capture(x, y, w, h, OptBool(req, "afterChange", false), (uint)Math.Clamp(OptInt(req, "dxgiWaitMs", 0), 0, 200))
                    : null;
                DesktopOps.ShotResult shot;
                try { shot = DesktopOps.CaptureScreenshot(x, y, w, h, Opt(req, "out"), ShotsDir, format, quality, scale, save, inline, guarded?.Image); }
                finally { guarded?.Image.Dispose(); }
                var sres = new JsonObject
                {
                    ["scope"] = scope, ["x"] = x, ["y"] = y,
                    ["srcWidth"] = w, ["srcHeight"] = h,
                    ["width"] = shot.Width, ["height"] = shot.Height,
                    ["format"] = shot.Format, ["captureMs"] = shot.ElapsedMs,
                };
                if (guarded != null)
                {
                    var gi = guarded.Info;
                    sres["captureInfo"] = new JsonObject
                    {
                        ["backend"] = "dxgi-guarded", ["route"] = gi.Route, ["reason"] = gi.Reason,
                        ["requestQpc"] = gi.RequestQpc, ["presentQpc"] = gi.PresentQpc == 0 ? null : gi.PresentQpc,
                        ["previousPresentQpc"] = gi.PreviousPresentQpc == 0 ? null : gi.PreviousPresentQpc,
                        ["acquireReturnQpc"] = gi.AcquireReturnQpc == 0 ? null : gi.AcquireReturnQpc,
                        ["accumulated"] = gi.Accumulated, ["probeChecked"] = gi.ProbeChecked, ["probeMismatch"] = gi.ProbeMismatch,
                        ["dxgiMs"] = Math.Round(gi.DxgiMs, 2), ["routeMs"] = Math.Round(gi.TotalMs, 2),
                        ["qpcFrequency"] = System.Diagnostics.Stopwatch.Frequency,
                    };
                }
                AttachImage(sres, shot, inline, shot.Format);
                return sres;
            }
            case "snapshot":
            {
                EnsureUnlocked(action);
                IntPtr hwnd;
                if (snapshotWait != null && snapshotWait.Window != 0) hwnd = snapshotWait.Window;
                else if (Opt(req, "window") is string sel) hwnd = new IntPtr(DesktopOps.ResolveWindow(sel).Hwnd);
                else
                {
                    hwnd = NativeMethods.GetForegroundWindow();
                    if (hwnd == IntPtr.Zero) throw new InvalidOperationException("no foreground window");
                }
                int depth = OptInt(req, "depth", 10);
                int max = OptInt(req, "max", 300);
                int[]? region = null;
                if (req["region"] is JsonArray regArr)
                {
                    if (regArr.Count != 4) throw new InvalidOperationException("region must be [x,y,w,h]");
                    region = regArr.Select(v => v!.GetValue<int>()).ToArray();
                }
                bool wantDiff = OptBool(req, "diff", false);
                // Speed-adopt item 3: narrowed search and skip-if-unchanged polling.
                string? query = req["query"] is JsonValue qv && qv.TryGetValue<string>(out var qs) ? qs : null;
                string? role = req["role"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : null;
                int? limit = null;
                if (req.ContainsKey("limit"))
                {
                    if (req["limit"] is not JsonValue lv || !lv.TryGetValue<int>(out int li))
                        throw new AgentError("BAD_ARGUMENT", "limit must be an integer");
                    limit = li;
                }
                if ((req.ContainsKey("query") && query == null) || (req.ContainsKey("role") && role == null))
                    throw new AgentError("BAD_ARGUMENT", "query and role must be strings");
                SnapshotQuery.Spec? querySpec;
                try { querySpec = SnapshotQuery.Parse(query, role, limit); }
                catch (ArgumentException ex) { throw new AgentError("BAD_ARGUMENT", ex.Message); }
                bool skipUnchanged = OptBool(req, "skipIfUnchanged", false);
                string? ifHash = null;
                if (req.ContainsKey("ifHash"))
                {
                    if (req["ifHash"] is not JsonValue hv || !hv.TryGetValue<string>(out ifHash) ||
                        ifHash.Length is < 1 or > 64)
                        throw new AgentError("BAD_ARGUMENT", "ifHash must be the hash string of an earlier snapshot answer");
                    skipUnchanged = true;
                }
                if ((req.ContainsKey("changes") || req.ContainsKey("mirror")) && !req.ContainsKey("deltaSession"))
                    throw new AgentError("BAD_ARGUMENT", "changes and mirror need deltaSession");
                if (req.ContainsKey("deltaSession") || req.ContainsKey("resetDelta") ||
                    req.ContainsKey("since") || req.ContainsKey("waitChangeMs"))
                {
                    if (querySpec != null || skipUnchanged)
                        throw new AgentError("BAD_ARGUMENT", "query/role/limit/skipIfUnchanged/ifHash are for plain snapshots; deltaSession already answers only changes");
                    if (req["deltaSession"] is not JsonValue key || !key.TryGetValue<string>(out var session) ||
                        string.IsNullOrWhiteSpace(session) || session.Length > 128 || wantDiff ||
                        depth < 0 || max < 1 || (req.ContainsKey("region") && region == null) ||
                        (req.ContainsKey("resetDelta") && (req["resetDelta"] is not JsonValue reset || !reset.TryGetValue<bool>(out _))))
                        throw new AgentError("BAD_ARGUMENT", "deltaSession requires a nonblank string up to 128 characters, depth >= 0, max >= 1, optional boolean resetDelta and no diff");
                    bool force = OptBool(req, "resetDelta", false);
                    long? since = null;
                    if (req.ContainsKey("since"))
                    {
                        if (req["since"] is not JsonValue number || !number.TryGetValue<long>(out var revision) || revision < 1)
                            throw new AgentError("BAD_ARGUMENT", "since must be a positive snapshot revision");
                        since = revision;
                    }
                    if (req.ContainsKey("waitChangeMs") && snapshotWait == null)
                        throw new AgentError("BAD_ARGUMENT", "waitChangeMs requires a standalone snapshot");
                    if (force && (since.HasValue || snapshotWait != null))
                        throw new AgentError("BAD_ARGUMENT", "resetDelta cannot be combined with since or waitChangeMs");
                    if (snapshotWait != null) snapshotWait.Window = hwnd;
                    // Speed-adopt item 2: changes=true answers deltas as an operation list
                    // (protocol v2); mirror=true returns the stored mirror without a UIA walk.
                    bool changeList = OptBool(req, "changes", false), mirror = OptBool(req, "mirror", false);
                    if (mirror)
                    {
                        if (force || since.HasValue || snapshotWait != null)
                            throw new AgentError("BAD_ARGUMENT", "mirror cannot be combined with resetDelta, since or waitChangeMs");
                        return UiaOps.Mirror(hwnd, depth, max, region, session)
                            ?? throw new AgentError("BAD_ARGUMENT", "no mirror for this deltaSession/window/depth/max/region yet: take a delta snapshot first");
                    }
                    return UiaOps.Delta(hwnd, depth, max, region, session, force, since, snapshotWait, changeList);
                }
                // A narrowed search scans more of the tree by default: the answer stays small anyway.
                if (querySpec != null && !req.ContainsKey("max")) max = 1000;
                var snap = UiaOps.Snapshot(hwnd, depth, max, region, wantDiff, OptBool(req, "batchProperties", false));
                var elements = snap.Elements;
                var changedEls = snap.Changed;
                int matched = 0;
                if (querySpec != null)
                {
                    var hits = elements.Where(e => SnapshotQuery.Matches(querySpec, e)).ToList();
                    matched = hits.Count;
                    elements = hits.Take(querySpec.Limit).Select(SnapshotQuery.Compact).ToList();
                    changedEls = changedEls?.Where(e => SnapshotQuery.Matches(querySpec, e)).Select(SnapshotQuery.Compact).ToList();
                }
                string? hash = null;
                if (skipUnchanged)
                {
                    string scopeKey = string.Join("|", hwnd.ToInt64(), depth, max, region == null ? "" : string.Join(",", region),
                        query ?? "", role ?? "", querySpec?.Limit ?? 0, wantDiff ? 1 : 0);
                    var all = elements.Concat(changedEls ?? []).Concat(snap.Removed ?? [])
                        .Select(d => (IReadOnlyDictionary<string, object>)d);
                    hash = SnapshotQuery.Hash(all, (snap.Truncated ? "T" : "") + "|" + matched);
                    if (UiaOps.Unchanged.Check(scopeKey, hash, ifHash))
                        return new JsonObject { ["unchanged"] = true, ["hash"] = hash, ["hwnd"] = hwnd.ToInt64() };
                }
                JsonNode window = querySpec == null
                    ? JsonNode.Parse(JsonSerializer.Serialize(snap.Window))!
                    : new JsonObject
                    {
                        ["hwnd"] = hwnd.ToInt64(), ["name"] = snap.Window["name"]?.ToString() ?? "",
                        ["keptElements"] = snap.Window["keptElements"] is int k ? k : 0, ["truncated"] = snap.Truncated,
                    };
                var data = new JsonObject
                {
                    ["window"] = window,
                    ["elements"] = ToJsonArr(elements),
                };
                if (querySpec != null)
                {
                    data["matched"] = matched;
                    if (matched > elements.Count) data["more"] = matched - elements.Count;
                }
                if (changedEls != null) data["changed"] = ToJsonArr(changedEls);
                if (snap.Removed != null) data["removed"] = ToJsonArr(snap.Removed);
                if (hash != null) data["hash"] = hash;
                return data;
            }
            case "links":
            {
                EnsureUnlocked(action);
                IntPtr hwnd;
                if (Opt(req, "window") is string lsel) hwnd = new IntPtr(DesktopOps.ResolveWindow(lsel).Hwnd);
                else
                {
                    hwnd = NativeMethods.GetForegroundWindow();
                    if (hwnd == IntPtr.Zero) throw new InvalidOperationException("no foreground window");
                }
                int max = OptInt(req, "max", LinkCore.DefaultMax);
                if (max < 1 || max > LinkCore.HardMax)
                    throw new AgentError("BAD_ARGUMENT", $"links max must be between 1 and {LinkCore.HardMax}");
                int ttlMs = OptInt(req, "ttlMs", 0);
                if (ttlMs < 0 || ttlMs > RefCore.MaxTtlMs)
                    throw new AgentError("BAD_ARGUMENT", $"links ttlMs must be 0 (default {RefCore.DefaultTtlMs}) or between {RefCore.MinTtlMs} and {RefCore.MaxTtlMs}");
                return LinkOps.Links(hwnd, max, Opt(req, "contains"), OptBool(req, "storeRefs", false), ttlMs);
            }
            case "verify":
            {
                EnsureUnlocked(action);
                IntPtr hwnd;
                if (Opt(req, "window") is string vsel) hwnd = new IntPtr(DesktopOps.ResolveWindow(vsel).Hwnd);
                else
                {
                    hwnd = NativeMethods.GetForegroundWindow();
                    if (hwnd == IntPtr.Zero) throw new InvalidOperationException("no foreground window");
                }
                RefOps.ResolveCheckRefs(req);
                return VerifyOps.Verify(hwnd, req);
            }
            case "transaction":
            {
                // Phase 3: one effectful operation as a verified
                // contract (preconditions -> write-ahead journal marker
                // -> execute once -> postconditions arbitrate). The
                // nested operation dispatches back into DispatchDesktop.
                EnsureUnlocked(action);
                return TransactionOps.Execute(req);
            }
            case "open-ref":
            {
                EnsureUnlocked(action);
                return RefOps.Open(req);
            }
            case "ref-put":
                return RefOps.Put(req);
            case "ref-list":
                return RefOps.List(req);
            case "ref-get":
                return RefOps.Get(req);
            case "journal":
                return JournalOps.Query(req);
            case "focus":
            {
                EnsureUnlocked(action);
                var win = DesktopOps.ResolveWindow(Req(req, "window"));
                bool okfg = DesktopOps.FocusWindow(new IntPtr(win.Hwnd));
                if (!okfg) { Thread.Sleep(150); okfg = DesktopOps.FocusWindow(new IntPtr(win.Hwnd)); }   // v1.4: one retry
                var (fh, _, fproc, ftitle) = DesktopOps.ForegroundInfo();
                if (!okfg && OptBool(req, "strict", false))
                    throw new AgentError("FOCUS_FAILED",
                        $"window {win.Hwnd} (\"{win.Title}\") could not be brought to the front; foreground is {fh} ({fproc} \"{ftitle}\")",
                        "Windows refused the foreground change (another window is being used, or a dialog/UAC is up); look at a screenshot, then retry. Do not send input meanwhile.",
                        new JsonObject { ["target"] = win.Hwnd, ["foreground"] = new JsonObject { ["hwnd"] = fh, ["process"] = fproc, ["title"] = ftitle } });
                return new JsonObject { ["hwnd"] = win.Hwnd, ["title"] = win.Title, ["process"] = win.ProcessName, ["foregroundNow"] = okfg };
            }
            case "close":
            {
                // v1.4: close ONE named window without keyboard input, so a focus
                // change in between cannot redirect it to the wrong window (Alt+F4
                // goes to whatever is in front). WM_CLOSE is the same request as the
                // title-bar X: the app may still ask "save changes?" -- that dialog
                // is reported, never answered here (unsaved work is never discarded).
                EnsureUnlocked(action);
                var win = DesktopOps.ResolveWindow(Req(req, "window"));
                if (Opt(req, "expectProcess") is string ep && !string.Equals(win.ProcessName, ep, StringComparison.OrdinalIgnoreCase))
                    throw new AgentError("WINDOW_MISMATCH", $"window {win.Hwnd} belongs to '{win.ProcessName}', not '{ep}'; nothing was closed",
                        "list windows again and pick the right hwnd", WinJson(win));
                if (Opt(req, "expectTitle") is string et && !win.Title.Contains(et, StringComparison.OrdinalIgnoreCase))
                    throw new AgentError("WINDOW_MISMATCH", $"window {win.Hwnd} title \"{win.Title}\" does not contain \"{et}\"; nothing was closed",
                        "list windows again and pick the right hwnd", WinJson(win));
                int timeoutMs = OptInt(req, "timeoutMs", 5000);
                var h = new IntPtr(win.Hwnd);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (!NativeMethods.PostMessageW(h, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                    throw new AgentError("CLOSE_FAILED", $"WM_CLOSE could not be posted to {win.Hwnd} (an elevated window refuses a non-elevated sender)", null, WinJson(win));
                while (sw.ElapsedMilliseconds < timeoutMs && NativeMethods.IsWindowAlive(h) && NativeMethods.IsWindowVisible(h))
                    Thread.Sleep(100);
                var res = WinJson(win);
                if (!NativeMethods.IsWindowAlive(h) || !NativeMethods.IsWindowVisible(h))
                {
                    res["closed"] = true; res["waitedMs"] = sw.ElapsedMilliseconds;
                    return res;
                }
                // still open: report the dialog that is most likely blocking it
                var dialogs = new JsonArray();
                IntPtr pop = NativeMethods.GetRelatedWindow(h, NativeMethods.GW_ENABLEDPOPUP);
                foreach (var w in DesktopOps.GetWindows(false))
                {
                    if (w.Hwnd == win.Hwnd) continue;
                    bool owned = NativeMethods.GetRelatedWindow(new IntPtr(w.Hwnd), NativeMethods.GW_OWNER) == h;
                    if (owned || w.Hwnd == pop.ToInt64() || w.Pid == win.Pid)   // ownerless MessageBox: same process
                        dialogs.Add(WinJson(w));
                }
                res["closed"] = false; res["waitedMs"] = sw.ElapsedMilliseconds; res["dialogs"] = dialogs;
                throw new AgentError("CLOSE_BLOCKED",
                    $"window {win.Hwnd} is still open after {timeoutMs} ms" + (dialogs.Count > 0 ? $"; {dialogs.Count} dialog(s) of the app are open (e.g. \"save changes?\")" : ""),
                    "snapshot the dialog and choose its button explicitly (Save / Don't save / Cancel) -- never discard work without the user's say; then run close again",
                    res);
            }
            case "click":
            {
                EnsureUnlocked(action);
                string button = Opt(req, "button") ?? "left";
                int count = OptInt(req, "count", 1);
                if (Opt(req, "selectTab") is string tabName)
                    return UiaOps.SelectTab(req["tabHwnd"]?.GetValue<long>() ?? 0, tabName);
                if (Opt(req, "element") is string eid)
                {
                    var r = UiaOps.ClickElement(eid, button, count);
                    return JsonNode.Parse(JsonSerializer.Serialize(r))!;
                }
                if (Opt(req, "anchorWindow") is string anchorSel && req["relX"] != null && req["relY"] != null)
                {
                    // Anchor-relative: offsets from a window's top-left; negative
                    // values count back from its right/bottom edge. Survives the
                    // window (and its internal panels) moving around.
                    var win = DesktopOps.ResolveWindow(anchorSel);
                    int relX = Req2(req, "relX"), relY = Req2(req, "relY");
                    int ax = relX >= 0 ? win.X + relX : win.X + win.Width + relX;
                    int ay = relY >= 0 ? win.Y + relY : win.Y + win.Height + relY;
                    DesktopOps.ClickAt(ax, ay, button, count);
                    return new JsonObject { ["how"] = "anchor-relative", ["x"] = ax, ["y"] = ay, ["anchor"] = win.Title, ["button"] = button, ["count"] = count };
                }
                if (req["ix"] != null)
                {
                    // Image coordinates: the caller points at a spot in an image of
                    // size imgW x imgH (e.g. a downscaled screenshot); the server
                    // converts to real pixels, so callers never do pixel math.
                    int iw = Req2(req, "imgW"), ih = Req2(req, "imgH");
                    double ix = req["ix"]!.GetValue<double>(), iy = req["iy"]!.GetValue<double>();
                    var (vx, vy, vw, vh) = DesktopOps.VirtualScreenRect();
                    int rx = vx + (int)Math.Round(ix * vw / iw);
                    int ry = vy + (int)Math.Round(iy * vh / ih);
                    DesktopOps.ClickAt(rx, ry, button, count);
                    return new JsonObject { ["how"] = "image-coordinate", ["x"] = rx, ["y"] = ry, ["button"] = button, ["count"] = count };
                }
                int x = OptInt(req, "x", int.MinValue), y = OptInt(req, "y", int.MinValue);
                if (x == int.MinValue || y == int.MinValue) throw new InvalidOperationException("click needs 'element' or 'x'+'y'");
                DesktopOps.ClickAt(x, y, button, count);
                return new JsonObject { ["how"] = "coordinate", ["x"] = x, ["y"] = y, ["button"] = button, ["count"] = count };
            }
            case "drag":
            {
                EnsureUnlocked(action);
                DesktopOps.Drag(Req2(req, "x1"), Req2(req, "y1"), Req2(req, "x2"), Req2(req, "y2"), Opt(req, "button") ?? "left");
                return new JsonObject { ["dragged"] = true };
            }
            case "scroll":
            {
                EnsureUnlocked(action);
                DesktopOps.ScrollAt(Req2(req, "x"), Req2(req, "y"), OptInt(req, "delta", -360), OptBool(req, "horizontal", false));
                return new JsonObject { ["scrolled"] = true };
            }
            case "move":
            {
                bool relative = OptBool(req, "relative", false);
                if (!relative && (req["steps"] != null || req["intervalMs"] != null))
                    throw new AgentError("BAD_ARGUMENT", "--steps/--interval-ms need --rel (for a smooth absolute move use path)", "capabilities --command move");
                int steps = OptInt(req, "steps", 1), intervalMs = OptInt(req, "intervalMs", RelMove.DefaultIntervalMs);
                if (relative && RelMove.Validate(steps, intervalMs) is string bad)
                    throw new AgentError("BAD_ARGUMENT", bad, "capabilities --command move");
                EnsureUnlocked(action);
                if (relative)
                {
                    int dx = Req2(req, "x"), dy = Req2(req, "y");
                    if (steps == 1)
                    {
                        DesktopOps.MoveRelative(dx, dy);           // unchanged 1.7.0 behaviour and response
                        return new JsonObject { ["moved"] = "relative" };
                    }
                    var parts = RelMove.Split(dx, dy, steps);
                    // Each part is due at start + i*interval (no drift). Sleep only while more than one coarse
                    // timer tick (~16 ms) remains: a hidden server process may not get 1 ms timer resolution.
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < parts.Length; i++)
                    {
                        double due = (double)i * intervalMs;
                        while (sw.Elapsed.TotalMilliseconds < due)
                        {
                            if (due - sw.Elapsed.TotalMilliseconds > 17) Thread.Sleep(1);
                            else Thread.Yield();
                        }
                        if (parts[i].dx != 0 || parts[i].dy != 0) DesktopOps.MoveRelative(parts[i].dx, parts[i].dy);
                    }
                    return new JsonObject
                    {
                        ["moved"] = "relative", ["dx"] = dx, ["dy"] = dy, ["steps"] = steps, ["intervalMs"] = intervalMs,
                        ["durationMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1)
                    };
                }
                DesktopOps.MoveMouse(Req2(req, "x"), Req2(req, "y"));
                return new JsonObject { ["moved"] = true };
            }
            case "mouse-stream":
            {
                // v1.7.2: [button down] -> relative deltas of <= step counts, interval apart -> [button up], in one
                // action. The button is released in finally, so a failed SendInput never leaves it held.
                int dx = OptInt(req, "dx", 0), dy = OptInt(req, "dy", 0);
                int step = OptInt(req, "step", MouseStream.DefaultStep);
                int intervalMs = OptInt(req, "intervalMs", MouseStream.DefaultIntervalMs);
                string button = (Opt(req, "button") ?? "none").Trim().ToLowerInvariant();
                int preMs = OptInt(req, "preMs", MouseStream.DefaultPreMs), postMs = OptInt(req, "postMs", MouseStream.DefaultPostMs);
                bool noCoalesce = OptBool(req, "noCoalesce", false);
                if (MouseStream.Validate(dx, dy, step, intervalMs, button, preMs, postMs) is string bad)
                    throw new AgentError("BAD_ARGUMENT", bad, "capabilities --command mouse-stream");
                EnsureUnlocked(action);
                var parts = MouseStream.Plan(dx, dy, step);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool pressed = false;
                int sent = 0; long sumX = 0, sumY = 0; double motionMs = 0;
                try
                {
                    if (button != "none")
                    {
                        DesktopOps.MouseButtonInPlace(button, true);
                        pressed = true;
                        if (preMs > 0) DesktopOps.PreciseWait(preMs);
                    }
                    double t0 = sw.Elapsed.TotalMilliseconds;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        // Each event is due at t0 + i*interval (no drift); same timing loop as move --rel --steps.
                        double due = t0 + (double)i * intervalMs;
                        while (sw.Elapsed.TotalMilliseconds < due)
                        {
                            if (due - sw.Elapsed.TotalMilliseconds > 17) Thread.Sleep(1);
                            else Thread.Yield();
                        }
                        if (parts[i].dx == 0 && parts[i].dy == 0) continue;
                        DesktopOps.MoveRelativeEx(parts[i].dx, parts[i].dy, noCoalesce);
                        sent++; sumX += parts[i].dx; sumY += parts[i].dy;
                    }
                    motionMs = sw.Elapsed.TotalMilliseconds - t0;
                    if (pressed && postMs > 0) DesktopOps.PreciseWait(postMs);
                }
                finally
                {
                    if (pressed) DesktopOps.MouseButtonInPlace(button, false);
                }
                return new JsonObject
                {
                    ["streamed"] = true, ["dx"] = sumX, ["dy"] = sumY, ["events"] = sent, ["step"] = step,
                    ["intervalMs"] = intervalMs, ["button"] = button,
                    ["preMs"] = button == "none" ? 0 : preMs, ["postMs"] = button == "none" ? 0 : postMs,
                    ["noCoalesce"] = noCoalesce,
                    ["motionMs"] = Math.Round(motionMs, 1), ["durationMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1)
                };
            }
            case "path":
            {
                EnsureUnlocked(action);
                if (req["points"] is not JsonArray pts || pts.Count == 0)
                    throw new InvalidOperationException("path needs 'points': [[x,y],...]");
                var list = new List<(int, int)>();
                var plist = new List<(int X, int Y, int? Pressure)>();
                bool anyPressure = false;
                foreach (var pt in pts)
                {
                    var a = pt as JsonArray ?? throw new InvalidOperationException("path point must be [x,y] or [x,y,pressure]");
                    if (a.Count < 2) throw new InvalidOperationException("path point must be [x,y] or [x,y,pressure]");
                    int? pp = a.Count >= 3 ? a[2]!.GetValue<int>() : null;
                    if (pp.HasValue) anyPressure = true;
                    list.Add((a[0]!.GetValue<int>(), a[1]!.GetValue<int>()));
                    plist.Add((a[0]!.GetValue<int>(), a[1]!.GetValue<int>(), pp));
                }
                int duration = OptInt(req, "duration", 500);
                // Pressure-carrying paths are drawn with the virtual pen
                // instead of the mouse: a "pressureProfile" (preset name), a
                // flat "pressure", or per-point pressures switch the step to
                // pen-stroke semantics. No pressure anywhere = the classic
                // mouse path, unchanged (backward compatible).
                string? profile = Opt(req, "pressureProfile");
                int peak = OptInt(req, "peakPressure", OptInt(req, "pressure", 1024));
                if (profile != null || anyPressure || req["pressure"] != null)
                {
                    var (pn, pms) = PenOps.PenStroke(PenTarget(req), plist, duration, profile, peak);
                    return new JsonObject { ["points"] = pn, ["durationMs"] = duration, ["actualMs"] = pms, ["pen"] = true, ["profile"] = profile ?? (anyPressure ? "per-point" : "constant"), ["peakPressure"] = peak };
                }
                var swp = System.Diagnostics.Stopwatch.StartNew();
                DesktopOps.MousePath(list, duration);
                swp.Stop();
                return new JsonObject { ["points"] = list.Count, ["durationMs"] = duration, ["actualMs"] = swp.ElapsedMilliseconds };
            }
            case "pen-down":
            {
                EnsureUnlocked(action);
                PenOps.PenDown(PenTarget(req), Req2(req, "x"), Req2(req, "y"), OptInt(req, "pressure", 1024));
                return new JsonObject { ["pen"] = "down", ["x"] = Req2(req, "x"), ["y"] = Req2(req, "y"), ["pressure"] = OptInt(req, "pressure", 1024) };
            }
            case "pen-move":
            {
                EnsureUnlocked(action);
                PenOps.PenMove(PenTarget(req), Req2(req, "x"), Req2(req, "y"), OptInt(req, "pressure", 1024));
                return new JsonObject { ["pen"] = "move", ["x"] = Req2(req, "x"), ["y"] = Req2(req, "y"), ["pressure"] = OptInt(req, "pressure", 1024) };
            }
            case "pen-up":
            {
                EnsureUnlocked(action);
                PenOps.PenUp(PenTarget(req));
                return new JsonObject { ["pen"] = "up" };
            }
            case "pen-stroke":
            {
                EnsureUnlocked(action);
                if (req["points"] is not JsonArray spts || spts.Count == 0)
                    throw new InvalidOperationException("pen-stroke needs 'points': [[x,y] or [x,y,pressure],...]");
                var slist = new List<(int X, int Y, int? Pressure)>();
                foreach (var pt in spts)
                {
                    var a = pt as JsonArray ?? throw new InvalidOperationException("pen-stroke point must be [x,y] or [x,y,pressure]");
                    if (a.Count < 2) throw new InvalidOperationException("pen-stroke point must be [x,y] or [x,y,pressure]");
                    slist.Add((a[0]!.GetValue<int>(), a[1]!.GetValue<int>(), a.Count >= 3 ? a[2]!.GetValue<int>() : null));
                }
                int sduration = OptInt(req, "duration", 500);
                string? sprofile = Opt(req, "pressureProfile");
                int speak = OptInt(req, "peakPressure", OptInt(req, "pressure", 1024));
                var (sn, sms) = PenOps.PenStroke(PenTarget(req), slist, sduration, sprofile, speak);
                return new JsonObject { ["points"] = sn, ["durationMs"] = sduration, ["actualMs"] = sms, ["profile"] = sprofile ?? "per-point/constant", ["peakPressure"] = speak };
            }
            case "keydown":
            {
                EnsureUnlocked(action);
                DesktopOps.KeyDown(Req(req, "key"));
                return new JsonObject { ["down"] = Req(req, "key") };
            }
            case "keyup":
            {
                EnsureUnlocked(action);
                DesktopOps.KeyUp(Req(req, "key"));
                return new JsonObject { ["up"] = Req(req, "key") };
            }
            case "hold":
            {
            EnsureUnlocked(action);
                int ms = OptInt(req, "ms", 0);
                if (ms <= 0 || ms > 60000) throw new InvalidOperationException("hold 'ms' must be 1..60000");
                long actual = DesktopOps.HoldKey(Req(req, "key"), ms);
                return new JsonObject { ["held"] = Req(req, "key"), ["requestedMs"] = ms, ["actualMs"] = actual, ["errorMs"] = actual - ms };
            }
            case "raw":
            {
                EnsureUnlocked(action);
                if (req["events"] is not JsonArray evs) throw new InvalidOperationException("raw needs 'events' array");
                int n = DesktopOps.RawSend(evs);
                return new JsonObject { ["sent"] = n };
            }
            case "sequence":
            {
                EnsureUnlocked(action);
                if (req["steps"] is not JsonArray steps) throw new InvalidOperationException("sequence needs 'steps' array");
                bool dryRun = OptBool(req, "dryRun", false);
                long guardHwnd = req["guardHwnd"] != null ? req["guardHwnd"]!.GetValue<long>()
                    : req["hwnd"] != null ? req["hwnd"]!.GetValue<long>() : 0;
                bool receipt = OptBool(req, "receipt", true);
                var seqRes = RunSequence(steps, dryRun, guardHwnd, receipt, OptBool(req, "inline", false), req);
                // A sequence that stopped on a failed step is a failed request,
                // not an ok one: surface its code at the top level, with the full
                // report (per-step results, failShot, and for condition waits the
                // failedCondition trace) in the error detail. Before this, the
                // envelope said ok:true and only data.error told the story, so a
                // caller keying on "ok" alone read a timed-out expect as success
                // (PRACTICAL trial finding, 2026-12-19).
                if (SequenceOutcome.FailureOf(seqRes) is { } seqFailure)
                    throw new AgentError(seqFailure.Code, seqFailure.Message, null, seqRes);
                // v1.5: "quiet" = on success return only the totals (no per-step
                // report, no receipt image path): the cheapest possible "it worked".
                if (OptBool(req, "quiet", false) && seqRes["error"] == null)
                {
                    var lean = new JsonObject { ["ok"] = true, ["executed"] = seqRes["executed"]!.DeepClone(), ["totalMs"] = seqRes["totalMs"]!.DeepClone() };
                    if (seqRes["choices"] != null) lean["choices"] = seqRes["choices"]!.DeepClone();
                    return lean;
                }
                return seqRes;
            }
            case "step":
            {
                // 1.7.1: act -> settle -> capture in ONE request (low-latency loop
                // for remote callers): optional sequence steps, then a fixed wait or
                // a wait-for-stillness, then a (by default inline JPEG) screenshot.
                EnsureUnlocked(action);
                var (settle, spec, perr) = StepSpec.Parse(req);
                if (perr != null || settle == null || spec == null)
                    throw new AgentError("BAD_ARGUMENT", perr ?? "bad step options", "capabilities --command step (usage)");
                var total = System.Diagnostics.Stopwatch.StartNew();
                var res = new JsonObject();
                bool failed = false;
                if (req["steps"] is JsonNode stn)
                {
                    if (stn is not JsonArray steps) throw new AgentError("BAD_ARGUMENT", "step: 'steps' must be an array of sequence steps", "e.g. [{\"do\":\"key\",\"keys\":\"w\"}]");
                    if (steps.Count > 0)
                    {
                        long guardHwnd = req["guardHwnd"] != null ? req["guardHwnd"]!.GetValue<long>()
                            : req["hwnd"] != null ? req["hwnd"]!.GetValue<long>() : 0;
                        var seqRes = RunSequence(steps, false, guardHwnd, false, false, req);
                        if (seqRes["error"] != null)
                        {
                            failed = true;
                            res["error"] = seqRes["error"]!.DeepClone();
                            res["code"] = seqRes["code"]?.DeepClone();
                            res["failedAt"] = seqRes["failedAt"]?.DeepClone();
                            res["sequence"] = seqRes;
                        }
                        else if (OptBool(req, "verbose", false)) res["sequence"] = seqRes;
                        else res["sequence"] = new JsonObject { ["executed"] = seqRes["executed"]!.DeepClone(), ["totalMs"] = seqRes["totalMs"]!.DeepClone() };
                        if (seqRes["choices"] != null && !failed && !OptBool(req, "verbose", false))
                            res["sequence"]!["choices"] = seqRes["choices"]!.DeepClone();
                    }
                }
                // The shot region (resolved now: the steps may have moved the window).
                var shotReq = new JsonObject();
                if (spec.Rect != null) shotReq["rect"] = new JsonArray(spec.Rect[0], spec.Rect[1], spec.Rect[2], spec.Rect[3]);
                if (spec.Client != null) shotReq["client"] = spec.Client;
                if (spec.Window != null) shotReq["window"] = spec.Window;
                var (x, y, w, h, scope) = ResolveShotRegion(shotReq);
                // Settle (skipped after a failed step: show the state as it is).
                var sres = new JsonObject { ["mode"] = failed ? "skipped" : settle.Mode };
                if (!failed && settle.Mode == SettleSpec.Fixed)
                {
                    if (settle.Ms > 0) DesktopOps.PreciseWait(settle.Ms);
                    sres["ms"] = settle.Ms;
                }
                else if (!failed && settle.Mode == SettleSpec.Stable)
                {
                    int sx = x, sy = y, swd = w, sh = h;
                    if (settle.Rect != null || settle.Client != null || settle.Window != null)
                    {
                        var rreq = new JsonObject();
                        if (settle.Rect != null) rreq["rect"] = new JsonArray(settle.Rect[0], settle.Rect[1], settle.Rect[2], settle.Rect[3]);
                        if (settle.Client != null) rreq["client"] = settle.Client;
                        if (settle.Window != null) rreq["window"] = settle.Window;
                        (sx, sy, swd, sh, _) = ResolveShotRegion(rreq);
                    }
                    var (stable, waited, changes) = WaitStableCore(sx, sy, swd, sh, settle.StableMs, settle.TimeoutMs);
                    // Not an error: an animated scene never holds still; report it and shoot anyway.
                    sres["stable"] = stable; sres["waitedMs"] = waited; sres["changes"] = changes;
                    if (!stable) sres["note"] = $"region kept changing for {settle.TimeoutMs} ms; captured anyway (for games use settle {{\"ms\":n}} or a static HUD rect)";
                }
                res["settle"] = sres;
                var shot = DesktopOps.CaptureScreenshot(x, y, w, h, null, ShotsDir, spec.Format, spec.Quality, spec.Scale, spec.Save, spec.Inline);
                var shotObj = new JsonObject
                {
                    ["scope"] = scope, ["x"] = x, ["y"] = y, ["srcWidth"] = w, ["srcHeight"] = h,
                    ["width"] = shot.Width, ["height"] = shot.Height, ["format"] = shot.Format, ["captureMs"] = shot.ElapsedMs,
                };
                AttachImage(shotObj, shot, spec.Inline, shot.Format);
                res["shot"] = shotObj;
                res["totalMs"] = total.ElapsedMilliseconds;
                return res;
            }
            case "type":
            {
                EnsureUnlocked(action);
                string text = Req(req, "text");
                DesktopOps.TypeText(text);
                return new JsonObject { ["typedChars"] = text.Length };
            }
            case "key":
            {
                EnsureUnlocked(action);
                DesktopOps.PressChord(Req(req, "chord"));
                return new JsonObject { ["pressed"] = Req(req, "chord") };
            }
            case "setvalue":
            {
                EnsureUnlocked(action);
                var r = UiaOps.SetValue(Req(req, "element"), Req(req, "text"));
                return JsonNode.Parse(JsonSerializer.Serialize(r))!;
            }
            case "scrollintoview":
            {
                EnsureUnlocked(action);
                var r = UiaOps.ScrollIntoView(Req(req, "element"));
                return JsonNode.Parse(JsonSerializer.Serialize(r))!;
            }
            case "launch":
            {
                EnsureUnlocked(action);
                int pid = DesktopOps.LaunchApp(Req(req, "app"), Opt(req, "args"));
                return new JsonObject { ["pid"] = pid, ["app"] = Req(req, "app") };
            }
            case "clipboard-get":
            {
                EnsureUnlocked(action);
                string text = InvokeOnUiThread(() => System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() : "");
                return new JsonObject { ["text"] = text };
            }
            case "clipboard-set":
            {
                EnsureUnlocked(action);
                string text = Req(req, "text");
                InvokeOnUiThread<object?>(() => { System.Windows.Forms.Clipboard.SetText(text); return null; });
                Log("clipboard-set", $"<{text.Length} chars>", true);
                return new JsonObject { ["set"] = true, ["chars"] = text.Length };
            }
            case "paste":
            {
                // One server-side operation: set the clipboard IN the interactive
                // session, read it back to verify, and only then press Ctrl+V.
                // (Clipboards are per-session; setting one from another session
                // silently pastes stale content -- observed 2026-11-12.)
                // v1.4: the readback is retried (a clipboard listener that opens
                // the clipboard right after our write made the single immediate
                // readback fail -- seen with several agents, 2026-11-19..28), the
                // failure says WHY (unreadable / overwritten by another process /
                // different text), and the caller can choose:
                //   verify  = strict (default: exact readback required) |
                //             lenient (also accept an unreadable or line-ending-only
                //             readback; a DIFFERENT text is still refused)
                //   fallback = none (default) | type (on refusal, type the text instead)
                EnsureUnlocked(action);
                string text;
                if (Opt(req, "ref") is string pasteRef)
                {
                    if (req.ContainsKey("text"))
                        throw new AgentError("BAD_ARGUMENT", "paste takes either 'text' or 'ref', not both");
                    text = RefOps.ResolveText(pasteRef);
                }
                else text = Req(req, "text");
                string verify = (Opt(req, "verify") ?? "strict").ToLowerInvariant();
                string fallback = (Opt(req, "fallback") ?? "none").ToLowerInvariant();
                if (verify is not ("strict" or "lenient"))
                    throw new AgentError("BAD_ARGUMENT", "paste --verify must be 'strict' or 'lenient'");
                if (fallback is not ("none" or "type"))
                    throw new AgentError("BAD_ARGUMENT", "paste --fallback must be 'none' or 'type'");
                int settleMs = req["settleMs"]?.GetValue<int>() ?? 80;
                var chk = InvokeOnUiThread(() => ClipboardSetAndVerify(text));
                bool proceed = chk.Kind == "exact" ||
                               (verify == "lenient" && chk.Kind is "normalized" or "unreadable");
                JsonObject? settle = null;
                if (proceed && settleMs > 0)
                {
                    // Clipboard listeners open the clipboard right after every change;
                    // a Ctrl+V that lands meanwhile is silently ignored by the target
                    // (reproduced 2026-11-28: readback exact, paste empty). Wait until
                    // the clipboard is free, and re-check nobody replaced our text.
                    settle = WaitClipboardSettled(settleMs, out _);
                    if (verify == "strict" && settle["free"]?.GetValue<bool>() == false)
                    {
                        proceed = false;    // a Ctrl+V now would most likely be ignored
                        chk = chk with { Kind = "busy", Owner = ClipboardOwnerProcess() };
                    }
                }
                // Last guard right before Ctrl+V (both modes): if anyone wrote to the
                // clipboard since OUR write, paste only when it still holds our text.
                // (An unchanged sequence number proves the content is ours even when it
                // could not be read back -- that is what makes lenient safe.)
                if (proceed && NativeMethods.GetClipboardSequenceNumber() != chk.SeqAfterSet)
                {
                    string now = InvokeOnUiThread(() =>
                    {
                        try { return System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() : ""; }
                        catch { return ""; }
                    });
                    if (now != text && !(verify == "lenient" && NormClip(now) == NormClip(text)))
                    {
                        proceed = false;
                        chk = chk with { Kind = "overwritten", SeqChanged = true, BackChars = now.Length, Owner = ClipboardOwnerProcess() };
                    }
                }
                if (proceed)
                {
                    DesktopOps.PressChord("ctrl+v");
                    var ok = new JsonObject
                    {
                        ["pasted"] = true, ["method"] = "paste", ["chars"] = text.Length,
                        ["verified"] = chk.Kind == "exact", ["readback"] = chk.ToJson(),
                    };
                    if (settle != null) ok["settle"] = settle;
                    if (chk.Kind != "exact") ok["warning"] = $"pasted with readback '{chk.Kind}' (verify=lenient)";
                    return ok;
                }
                if (fallback == "type")
                {
                    DesktopOps.TypeText(text);
                    return new JsonObject
                    {
                        ["pasted"] = false, ["typed"] = true, ["method"] = "type", ["chars"] = text.Length,
                        ["fallbackReason"] = chk.Kind, ["readback"] = chk.ToJson(),
                    };
                }
                string code = chk.Kind switch
                {
                    "set-failed" or "busy" => "PASTE_CLIPBOARD_BUSY",
                    "unreadable" => "PASTE_READBACK_UNREADABLE",
                    "overwritten" => "PASTE_CLIPBOARD_OVERWRITTEN",
                    _ => "PASTE_READBACK_MISMATCH",
                };
                throw new AgentError(code,
                    $"clipboard readback {chk.Kind}; refusing to paste (nothing was pressed)",
                    "retry with --fallback type (types the same text instead), or use: type <text>" +
                    (chk.Kind is "unreadable" or "normalized" ? "; --verify lenient would accept this readback" : ""),
                    chk.ToJson());
            }
            default:
                throw new InvalidOperationException($"unknown action '{action}'");
        }
    }

    /// <summary>Result of a clipboard write + readback. Kind: exact | normalized
    /// (equal after CRLF->LF and trailing-NUL trim) | unreadable (empty or the
    /// clipboard could not be opened) | overwritten (another process wrote after
    /// us) | different | set-failed | busy (still held by another process after
    /// the settle wait, so a Ctrl+V would most likely be ignored).</summary>
    private sealed record ClipCheck(string Kind, int Attempts, int BackChars, int FirstDiffAt,
                                    string? Owner, bool SeqChanged, string? Error)
    {
        /// <summary>Clipboard sequence number right after our own write.</summary>
        public uint SeqAfterSet { get; init; }
        public JsonObject ToJson()
        {
            var o = new JsonObject { ["kind"] = Kind, ["attempts"] = Attempts, ["backChars"] = BackChars };
            if (FirstDiffAt >= 0) o["firstDiffAt"] = FirstDiffAt;
            if (Owner != null) o["clipboardOwner"] = Owner;
            if (SeqChanged) o["changedByOther"] = true;
            if (Error != null) o["error"] = Error;
            return o;
        }
    }

    /// <summary>Wait at least minMs, then until the clipboard can be opened (nobody
    /// holds it), at most ~600 ms more. replaced = the clipboard changed meanwhile.</summary>
    private static JsonObject WaitClipboardSettled(int minMs, out bool replaced)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        uint seq0 = NativeMethods.GetClipboardSequenceNumber();
        Thread.Sleep(minMs);
        int busy = 0; bool free = false;
        while (sw.ElapsedMilliseconds < minMs + 600)
        {
            if (NativeMethods.OpenClipboard(IntPtr.Zero)) { NativeMethods.CloseClipboard(); free = true; break; }
            busy++;
            Thread.Sleep(20);
        }
        replaced = NativeMethods.GetClipboardSequenceNumber() != seq0;
        var o = new JsonObject { ["waitedMs"] = sw.ElapsedMilliseconds, ["free"] = free };
        if (busy > 0) o["busyPolls"] = busy;
        if (replaced) o["changedMeanwhile"] = true;
        return o;
    }

    private static string NormClip(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\0');

    private static string? ClipboardOwnerProcess()
    {
        try
        {
            IntPtr h = NativeMethods.GetClipboardOwner();
            if (h == IntPtr.Zero) return null;
            NativeMethods.GetWindowPid(h, out uint pid);
            return pid == 0 ? null : System.Diagnostics.Process.GetProcessById((int)pid).ProcessName;
        }
        catch { return null; }
    }

    /// <summary>Must run on the STA UI thread.</summary>
    private static ClipCheck ClipboardSetAndVerify(string text)
    {
        try { System.Windows.Forms.Clipboard.SetText(text); }
        catch (Exception ex) { return new ClipCheck("set-failed", 0, 0, -1, ClipboardOwnerProcess(), false, ex.Message); }
        uint seq0 = NativeMethods.GetClipboardSequenceNumber();
        string? back = null; string? err = null; int attempts = 0;
        int[] waits = { 0, 30, 60, 120, 250, 400 };     // ~0.9 s worst case
        foreach (int w in waits)
        {
            if (w > 0) Thread.Sleep(w);
            attempts++;
            try
            {
                back = System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() : "";
                err = null;
            }
            catch (Exception ex) { back = null; err = ex.Message; }
            if (back == text) return new ClipCheck("exact", attempts, back.Length, -1, null, false, null) { SeqAfterSet = seq0 };
        }
        bool seqChanged = NativeMethods.GetClipboardSequenceNumber() != seq0;
        string? owner = ClipboardOwnerProcess();
        if (string.IsNullOrEmpty(back))
            return new ClipCheck(seqChanged ? "overwritten" : "unreadable", attempts, 0, -1, owner, seqChanged, err) { SeqAfterSet = seq0 };
        if (NormClip(back) == NormClip(text))
            return new ClipCheck("normalized", attempts, back.Length, -1, owner, seqChanged, null) { SeqAfterSet = seq0 };
        int d = 0;
        while (d < back.Length && d < text.Length && back[d] == text[d]) d++;
        return new ClipCheck(seqChanged ? "overwritten" : "different", attempts, back.Length, d, owner, seqChanged, null) { SeqAfterSet = seq0 };
    }

    /// <summary>FNV-1a over the region's pixels (wait-stable).</summary>
    private static ulong RegionHash(int x, int y, int w, int h)
    {
        using var bmp = DesktopOps.CaptureBitmap(x, y, w, h);
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            ulong hash = 14695981039346656037UL;
            var row = new byte[bmp.Width * 4];
            for (int r = 0; r < bmp.Height; r++)
            {
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + r * data.Stride, row, 0, row.Length);
                foreach (byte b in row) { hash ^= b; hash *= 1099511628211UL; }
            }
            return hash;
        }
        finally { bmp.UnlockBits(data); }
    }

    private static JsonObject WinJson(DesktopOps.WinInfo w) => new()
    {
        ["hwnd"] = w.Hwnd, ["title"] = w.Title, ["process"] = w.ProcessName, ["pid"] = w.Pid, ["className"] = w.ClassName,
    };

    private static JsonArray ToJsonArr(List<Dictionary<string, object>> items)
    {
        var arr = new JsonArray();
        foreach (var e in items) arr.Add(JsonNode.Parse(JsonSerializer.Serialize(e)));
        return arr;
    }

    /// <summary>Evaluate a condition object against the live desktop.
    /// Keys (all specified keys must hold): "process" = foreground process name
    /// equals, "window" = foreground title contains, "uiaText" = some element
    /// name in the foreground window contains the text.</summary>
    private static bool ConditionMet(JsonObject cond, out string observed, ChoiceObservation? sample = null)
    {
        if (cond.ContainsKey("event") || cond.ContainsKey("any"))
            throw new AgentError("BAD_ARGUMENT", "event alternatives require standalone wait-for --any");
        var (hwnd, _, proc, title) = sample?.Foreground ?? DesktopOps.ForegroundInfo();
        observed = $"process={proc} title=\"{title}\"";
        if (cond["process"] is JsonNode pn && !string.Equals(proc, pn.GetValue<string>(), StringComparison.OrdinalIgnoreCase)) return false;
        if (cond["window"] is JsonNode wn && !title.Contains(wn.GetValue<string>(), StringComparison.OrdinalIgnoreCase)) return false;
        if (cond["uiaText"] is JsonNode un)
        {
            if (hwnd == 0 || !UiaOps.ContainsText(new IntPtr(hwnd), un.GetValue<string>())) return false;
        }
        // "pixel": [x, y, "#RRGGBB", tol?] — the screen point has (about) this color.
        if (cond["pixel"] is JsonArray pa && pa.Count >= 3)
        {
            int px = pa[0]!.GetValue<int>(), py = pa[1]!.GetValue<int>();
            var want = DesktopOps.ParseHex(pa[2]!.GetValue<string>());
            int tol = pa.Count >= 4 ? pa[3]!.GetValue<int>() : 16;
            var got = DesktopOps.GetPixel(px, py);
            observed += $" pixel({px},{py})={DesktopOps.Hex(got.R, got.G, got.B)} want {pa[2]!.GetValue<string>()}±{tol}";
            if (!DesktopOps.ColorClose(got, want, tol)) return false;
        }
        // "regionDominant": [x, y, w, h, "#RRGGBB", tol?, minFrac?] — at least
        // minFrac (default 0.5) of the region is (about) this color.
        if (cond["regionDominant"] is JsonArray ra && ra.Count >= 5)
        {
            int rx = ra[0]!.GetValue<int>(), ry = ra[1]!.GetValue<int>(), rw = ra[2]!.GetValue<int>(), rh = ra[3]!.GetValue<int>();
            var want = DesktopOps.ParseHex(ra[4]!.GetValue<string>());
            int tol = ra.Count >= 6 ? ra[5]!.GetValue<int>() : 16;
            double minFrac = ra.Count >= 7 ? ra[6]!.GetValue<double>() : 0.5;
            double frac = DesktopOps.ColorFraction(rx, ry, rw, rh, want, tol);
            observed += $" regionFrac({rx},{ry},{rw}x{rh})={frac:F3} want >={minFrac:F2} of {ra[4]!.GetValue<string>()}±{tol}";
            if (frac < minFrac) return false;
        }
        // v1.5 keys -----------------------------------------------------------
        // "windowExists": some visible window's title contains this (a dialog that
        // opened behind or beside the foreground counts too).
        if (cond["windowExists"] is JsonNode we)
        {
            string want = we.GetValue<string>();
            var hit = (sample?.Windows ?? DesktopOps.GetWindows(includeCloaked: false)).FirstOrDefault(w => w.Title.Contains(want, StringComparison.OrdinalIgnoreCase));
            observed += hit != null ? $" windowExists(\"{want}\")=[{hit.Hwnd}] \"{hit.Title}\"" : $" windowExists(\"{want}\")=none";
            if (hit == null) return false;
        }
        // "windowGone": no visible window's title contains this (the dialog closed).
        if (cond["windowGone"] is JsonNode wg)
        {
            string want = wg.GetValue<string>();
            var hit = (sample?.Windows ?? DesktopOps.GetWindows(includeCloaked: false)).FirstOrDefault(w => w.Title.Contains(want, StringComparison.OrdinalIgnoreCase));
            observed += hit != null ? $" windowGone(\"{want}\") still open: [{hit.Hwnd}] \"{hit.Title}\"" : $" windowGone(\"{want}\")=yes";
            if (hit != null) return false;
        }
        // "text": OCR finds this text in "textRect" [x,y,w,h] (default: the
        // foreground window). For custom-drawn UIs where uiaText sees nothing.
        if (cond["text"] is JsonNode tn)
        {
            string want = tn.GetValue<string>();
            int tx, ty, tw, th;
            if (cond["textRect"] is JsonArray tr && tr.Count == 4)
                (tx, ty, tw, th) = (tr[0]!.GetValue<int>(), tr[1]!.GetValue<int>(), tr[2]!.GetValue<int>(), tr[3]!.GetValue<int>());
            else if (hwnd != 0 && NativeMethods.GetWindowRect(new IntPtr(hwnd), out var rc) && rc.Width > 0 && rc.Height > 0)
                (tx, ty, tw, th) = (rc.Left, rc.Top, rc.Width, rc.Height);
            else (tx, ty, tw, th) = DesktopOps.VirtualScreenRect();
            using var bmp = DesktopOps.CaptureBitmap(tx, ty, tw, th);
            var m = OcrOps.FindText(bmp, want, cond["textLang"]?.GetValue<string>());
            observed += m != null ? $" text(\"{want}\") at {tx + m.X},{ty + m.Y}" : $" text(\"{want}\") not found in {tx},{ty},{tw}x{th}";
            if (m == null) return false;
        }
        // "not": a nested condition that must NOT hold (e.g. {"not":{"pixel":[..]}}).
        if (cond["not"] is JsonObject neg)
        {
            bool inner = ConditionMet(neg, out string negObs, sample);
            observed += $" not({negObs.Trim()})={(inner ? "held -> fail" : "ok")}";
            if (inner) return false;
        }
        return true;
    }

    /// <summary>The screen area a condition looks at (for failure evidence):
    /// textRect, a regionDominant/regionChanged rect, or a box around a pixel.
    /// Null = no specific area (the foreground window is used).</summary>
    private static int[]? CondRect(JsonObject cond)
    {
        static int I(JsonArray a, int i) => a[i]!.GetValue<int>();
        if (cond["textRect"] is JsonArray t && t.Count == 4) return new[] { I(t, 0), I(t, 1), I(t, 2), I(t, 3) };
        foreach (string k in new[] { "regionDominant", "regionChanged" })
            if (cond[k] is JsonArray r && r.Count >= 4) return new[] { I(r, 0), I(r, 1), I(r, 2), I(r, 3) };
        foreach (string k in new[] { "pixel", "pixelChanged" })
            if (cond[k] is JsonArray p && p.Count >= 2) return new[] { I(p, 0) - 80, I(p, 1) - 60, 160, 120 };
        if (cond["not"] is JsonObject n) return CondRect(n);
        return null;
    }

    /// <summary>Condition keys understood by ConditionMet (used to split a
    /// checkpoint step and to validate wait-for).</summary>
    private static readonly string[] ConditionKeys =
        { "process", "window", "uiaText", "pixel", "regionDominant", "windowExists", "windowGone", "text", "textRect", "textLang", "not" };

    private sealed class ChoiceObservation
    {
        internal readonly (long, int, string, string) Foreground = DesktopOps.ForegroundInfo();
        private List<DesktopOps.WinInfo>? _windows;
        internal List<DesktopOps.WinInfo> Windows => _windows ??= DesktopOps.GetWindows(includeCloaked:false);
    }

    private static LocalChoice ParseChoice(JsonObject spec, bool acting)
    {
        try { return new LocalChoice(spec, acting); }
        catch (ArgumentException e) { throw new AgentError("BAD_ARGUMENT", e.Message); }
    }

    private static void CheckChoiceTarget(long guard)
    {
        if (!_running || File.Exists(StopPath)) throw new InvalidOperationException("choice stopped");
        EnsureUnlocked("choice");
        if (guard != 0 && NativeMethods.GetForegroundWindow().ToInt64() != guard)
            throw new AgentError("WINDOW_NOT_FOREGROUND", "choice target is no longer in front");
    }

    private static readonly SemaphoreSlim ProgramSlot = new(1, 1);

    /// <summary>Check every key a program can send with the resolver its step will use at run time:
    /// a hold goes through HoldKey (names, vk:, scan:), a key chord through the name resolver.</summary>
    internal static void CheckProgramKeys(IEnumerable<JsonObject> actions)
    {
        try
        {
            foreach (var step in actions)
            {
                if (step["chord"] is JsonNode chord)
                    foreach (var part in ((string)chord!).Split('+')) DesktopOps.ResolveKey(part);
                if (step["key"] is JsonNode key) DesktopOps.ResolveKeyToken((string)key!);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException)
        {
            throw new AgentError("BAD_ARGUMENT", ex.Message);
        }
    }

    private static JsonObject RunProgram(JsonObject request)
    {
        if (request["program"] is not JsonObject graph)
            throw new AgentError("BAD_ARGUMENT", "program requires a state graph");
        LocalProgram program;
        try { program = new LocalProgram(graph); }
        catch (ArgumentException ex) { throw new AgentError("BAD_ARGUMENT", ex.Message); }
        bool dry = OptBool(request, "dryRun", false);
        long hwnd = request["hwnd"]?.GetValue<long>() ?? 0;
        if (!dry && program.Acting && (hwnd <= 0 || string.IsNullOrWhiteSpace(Opt(request, "owner"))))
            throw new AgentError("BAD_ARGUMENT", "acting programs require --hwnd and --owner");
        CheckProgramKeys(program.Actions);
        if (!ProgramSlot.Wait(0)) throw new AgentError("BAD_ARGUMENT", "another program is running");
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            NativeMethods.GetWindowThreadProcessId((IntPtr)hwnd, out uint pid);
            void Guard()
            {
                CheckChoiceTarget(hwnd);
                if (hwnd != 0 && (pid == 0 || NativeMethods.GetWindowThreadProcessId((IntPtr)hwnd, out uint now) == 0 || now != pid))
                    throw new AgentError("WINDOW_MISMATCH", "program target process changed");
                if (!dry && program.Acting) LeaseGate(request, "program");
            }
            ChoiceObservation? observation = null;
            return program.Run(() => clock.ElapsedMilliseconds, Thread.Sleep, poll =>
            {
                DesktopGate.Wait();
                try { Guard(); observation = new ChoiceObservation(); poll(); }
                finally { DesktopGate.Release(); }
            }, condition => ConditionMet(condition, out _, observation), step =>
            {
                Guard();
                DispatchDesktop((string)step["do"]!, SubRequest(step));
            }, dry);
        }
        finally { ProgramSlot.Release(); }
    }

    private static int SelectCase(LocalChoice choice, long guard, bool standalone, out long waited)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int result = choice.Select(() =>
        {
            if (standalone) DesktopGate.Wait();
            try
            {
                CheckChoiceTarget(guard);
                var sample = new ChoiceObservation();
                return choice.FirstMatch(condition => ConditionMet(condition, out _, sample));
            }
            finally { if (standalone) DesktopGate.Release(); }
        }, () => clock.ElapsedMilliseconds, Thread.Sleep);
        waited = clock.ElapsedMilliseconds;
        if (result < 0)
            throw new AgentError("WAIT_TIMEOUT", "no alternative held for the requested duration",
                null, new JsonObject { ["waitedMs"] = waited });
        return result;
    }

    private static JsonObject ReadEvents(JsonObject req, bool select)
    {
        void Check()
        {
            if (!_running || File.Exists(StopPath)) throw new InvalidOperationException("event wait stopped");
            if (select) EnsureUnlocked("wait-for");
        }
        JsonObject result;
        try { result = WatchOps.EventLog.Read(req, select, Check); }
        catch (ArgumentException ex) { throw new AgentError("BAD_ARGUMENT", ex.Message); }
        if (select && !result["met"]!.GetValue<bool>())
            throw new AgentError("WAIT_TIMEOUT", "no matching event before timeout", null, result);
        return result;
    }

    private static JsonObject WaitAny(JsonObject req, bool standalone)
    {
        if (req.ContainsKey("cond")) throw new AgentError("BAD_ARGUMENT", "choose either cond or any");
        if (req["any"] is JsonArray alternatives && alternatives.Any(c => c is JsonObject o && o.ContainsKey("event")))
        {
            if (!standalone) throw new AgentError("BAD_ARGUMENT", "event alternatives require a standalone wait-for");
            return ReadEvents(req, select:true);
        }
        if (req.ContainsKey("since")) throw new AgentError("BAD_ARGUMENT", "since requires event alternatives");
        int matched = SelectCase(ParseChoice(req, false), 0, standalone, out long waited);
        return new JsonObject { ["met"] = true, ["matched"] = matched, ["waitedMs"] = waited };
    }

    private static bool WaitForCondition(JsonObject cond, int timeoutMs, out string observed)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (ConditionMet(cond, out observed)) return true;
            if (sw.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep(150);
        }
    }

    /// <summary>Validate a waitPolicy node strictly (BAD_ARGUMENT before any
    /// side effect). timeoutKey names the sibling timeout field the policy
    /// applies to; the timeout itself must be an explicit integer in
    /// 100..60000 when present.</summary>
    private static WaitPolicy ParseWaitPolicy(JsonNode? node, JsonObject holder, string timeoutKey, int defaultTimeoutMs, out int timeoutMs)
    {
        timeoutMs = defaultTimeoutMs;
        if (holder.ContainsKey(timeoutKey))
        {
            string? terr = WaitCore.ValidateTimeout(holder[timeoutKey], timeoutKey);
            if (terr != null) throw new AgentError("BAD_ARGUMENT", terr);
            timeoutMs = holder[timeoutKey]!.GetValue<int>();
        }
        var (policy, error) = WaitCore.ParsePolicy(node, timeoutMs);
        if (error != null) throw new AgentError("BAD_ARGUMENT", error);
        return policy!;
    }

    /// <summary>Standalone wait-for with waitPolicy=signal. Runs outside the
    /// gate-held dispatch: DesktopGate is taken only around each condition
    /// evaluation, so other desktop work is not blocked while waiting.</summary>
    private static JsonObject WaitForSignalStandalone(JsonObject req)
    {
        EnsureUnlocked("wait-for");
        if (req.ContainsKey("any"))
            throw new AgentError("BAD_ARGUMENT", "waitPolicy cannot be combined with any");
        if (req["cond"] is not JsonObject cond || cond.Count == 0)
            throw new AgentError("BAD_ARGUMENT", "wait-for needs a condition",
                "e.g. wait-for --window-exists \"名前を付けて保存\" --wait-policy signal");
        foreach (var kv in cond)
            if (!ConditionKeys.Contains(kv.Key))
                throw new AgentError("BAD_ARGUMENT", $"unknown condition key '{kv.Key}'", "keys: " + string.Join(", ", ConditionKeys));
        var policy = ParseWaitPolicy(req["waitPolicy"], req, "timeoutMs", 5000, out int timeoutMs);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (WaitForCondition(cond, timeoutMs, policy, standalone: true, out string obs, out var stats))
            return new JsonObject { ["met"] = true, ["waitedMs"] = sw.ElapsedMilliseconds, ["observed"] = obs.Trim(), ["waitStats"] = stats };
        var detail = new JsonObject { ["waitedMs"] = sw.ElapsedMilliseconds, ["observed"] = obs.Trim(), ["waitStats"] = stats };
        if (OptBool(req, "failShot", true) && ObserveOps.FailShot(ShotsDir, CondRect(cond)) is string fp) detail["failShot"] = fp;
        throw new AgentError("WAIT_TIMEOUT", $"condition not met within {timeoutMs} ms: {cond.ToJsonString()}",
            "look at 'observed' first; open failShot only if that is not enough", detail);
    }

    /// <summary>SPEC-3 signal wait: notifications (WinEvent for window-family
    /// conditions, SnapshotSignal for uiaText) wake an immediate re-evaluation;
    /// the 150 ms periodic re-check stays as the safety net, and stability
    /// (stableMs) is timed from the first true observation and reset by any
    /// false one. In a sequence (standalone=false) the caller's exclusivity is
    /// kept for the whole wait; standalone waits take DesktopGate only around
    /// evaluations. Callbacks never take the gate. Subscriptions are always
    /// released, and at most WaitCore.MaxConcurrentWaits signal waits run at
    /// once (beyond that, or when a subscription fails, the wait degrades to
    /// the periodic check and reports source "poll").</summary>
    private static bool WaitForCondition(JsonObject cond, int timeoutMs, WaitPolicy policy, bool standalone, out string observed, out JsonObject waitStats)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ctx = new WaitContext(0, timeoutMs, policy.StableMs);
        var wanted = WaitCore.Classify(cond);
        using var slot = WaitSlots.TryAcquire();
        // Test hook (acceptance harness only): AHK_WAIT_DROP_SIGNALS=1 drops
        // every notification so the periodic safety net is measured alone.
        bool dropSignals = Environment.GetEnvironmentVariable("AHK_WAIT_DROP_SIGNALS") == "1";
        WinEventSignal? winSig = null;
        SnapshotSignal? uiaSig = null;
        long uiaHwnd = 0;
        bool uiaWanted = wanted.HasFlag(WaitSource.Uia);
        int lastWinCount = 0;
        bool fallback = false;
        observed = "";
        string EffectiveSource()
        {
            var eff = WaitSource.Poll;
            if (winSig != null) eff |= WaitSource.Window;
            if (uiaSig != null) eff |= WaitSource.Uia;
            return WaitCore.SourceName(eff);
        }
        try
        {
            if (slot != null && !dropSignals && wanted.HasFlag(WaitSource.Window))
            {
                var ws = new WinEventSignal();
                if (ws.Available) { winSig = ws; lastWinCount = ws.Count; }
                else ws.Dispose();
            }
            while (true)
            {
                if (!_running || File.Exists(StopPath)) throw new InvalidOperationException("wait stopped");
                long now = sw.ElapsedMilliseconds;
                bool met;
                if (standalone)
                {
                    DesktopGate.Wait();
                    try { met = ConditionMet(cond, out observed); }
                    finally { DesktopGate.Release(); }
                }
                else met = ConditionMet(cond, out observed);
                // (Re)attach the UIA signal to the current foreground window.
                if (slot != null && !dropSignals && uiaWanted)
                {
                    long fg = DesktopOps.ForegroundInfo().Hwnd;
                    if (fg != 0 && fg != uiaHwnd)
                    {
                        uiaSig?.Dispose();
                        uiaSig = new SnapshotSignal();
                        uiaSig.Listen((nint)fg);
                        uiaHwnd = fg;
                    }
                }
                if (ctx.RecordCheck(now, met, fallback)) { waitStats = ctx.Stats(EffectiveSource()); return true; }
                if (now >= ctx.DeadlineMs) { waitStats = ctx.Stats(EffectiveSource()); return false; }
                long wake = ctx.NextWakeMs(sw.ElapsedMilliseconds);
                bool stableWake = ctx.LastMet && ctx.FirstTrueMs is long ft && ft + ctx.StableMs == wake && wake < ctx.NextPeriodicMs;
                int waitMs = (int)Math.Max(0, Math.Min(wake - sw.ElapsedMilliseconds, ctx.DeadlineMs - sw.ElapsedMilliseconds));
                bool signalled = false;
                if (waitMs > 0)
                {
                    var handles = new List<WaitHandle>();
                    if (winSig != null) handles.Add(winSig.WakeHandle);
                    if (uiaSig != null) handles.Add(uiaSig.WakeHandle);
                    if (handles.Count > 0)
                    {
                        int idx = WaitHandle.WaitAny(handles.ToArray(), waitMs);
                        if (idx != WaitHandle.WaitTimeout)
                        {
                            signalled = true;
                            if (uiaSig != null && idx == handles.IndexOf(uiaSig.WakeHandle)) ctx.OnSignal(ctx.Generation);
                        }
                    }
                    else Thread.Sleep(waitMs);
                }
                if (winSig != null)
                {
                    int c = winSig.Count;
                    if (c != lastWinCount)
                    {
                        int delta = c - lastWinCount;
                        lastWinCount = c;
                        winSig.Consume();
                        for (int k = 0; k < delta; k++) ctx.OnSignal(ctx.Generation);
                        signalled = true;
                    }
                }
                fallback = !ctx.SignalPending && !stableWake && !signalled;
            }
        }
        finally
        {
            ctx.MarkDisposed();
            uiaSig?.Dispose();
            winSig?.Dispose();
        }
    }

    private static readonly HashSet<string> StepControlKeys = new(StringComparer.Ordinal)
    {
        "do", "delay", "precond", "expect", "precondTimeoutMs", "expectTimeoutMs", "waitPolicy",
        "pixel", "regionDominant", "pixelChanged", "regionChanged", "settle",
        "windowExists", "windowGone", "textRect", "textLang", "not",
    };

    private static JsonObject SubRequest(JsonObject stepObj)
    {
        var sub = new JsonObject();
        foreach (var kv in stepObj)
        {
            if (StepControlKeys.Contains(kv.Key)) continue;
            sub[kv.Key] = kv.Value?.DeepClone();
        }
        return sub;
    }

    /// <summary>A {"do":"checkpoint"} step: verify observable state NOW and fail
    /// the sequence if it does not hold. Accepts the ConditionMet keys
    /// (process/window/uiaText/pixel/regionDominant) plus, against the baseline
    /// captured at sequence start: "pixelChanged": [x, y, tol?] and
    /// "regionChanged": [x, y, w, h, minFrac?].</summary>
    private static void EvaluateCheckpoint(JsonObject step, System.Drawing.Bitmap? baseline, int vx, int vy)
    {
        if (step.ContainsKey("event") || step.ContainsKey("any"))
            throw new AgentError("BAD_ARGUMENT", "event alternatives require standalone wait-for --any");
        var cond = new JsonObject();
        foreach (string k in ConditionKeys)
            if (step[k] != null) cond[k] = step[k]!.DeepClone();
        if (cond.Count > 0 && !ConditionMet(cond, out string obs))
            throw new InvalidOperationException($"checkpoint failed: {obs}");
        if (step["pixelChanged"] is JsonArray pc && pc.Count >= 2)
        {
            if (baseline == null) throw new InvalidOperationException("pixelChanged checkpoint: no baseline captured");
            int px = pc[0]!.GetValue<int>(), py = pc[1]!.GetValue<int>();
            int tol = pc.Count >= 3 ? pc[2]!.GetValue<int>() : 24;
            var before = baseline.GetPixel(px - vx, py - vy);
            var now = DesktopOps.GetPixel(px, py);
            if (DesktopOps.ColorClose(now, (before.R, before.G, before.B), tol))
                throw new InvalidOperationException($"checkpoint failed: pixel({px},{py}) did not change (still {DesktopOps.Hex(now.R, now.G, now.B)})");
        }
        if (step["regionChanged"] is JsonArray rc && rc.Count >= 4)
        {
            if (baseline == null) throw new InvalidOperationException("regionChanged checkpoint: no baseline captured");
            int rx = rc[0]!.GetValue<int>(), ry = rc[1]!.GetValue<int>(), rw = rc[2]!.GetValue<int>(), rh = rc[3]!.GetValue<int>();
            double minFrac = rc.Count >= 5 ? rc[4]!.GetValue<double>() : 0.01;
            using var cur = DesktopOps.CaptureBitmap(rx, ry, rw, rh);
            using var baseCrop = baseline.Clone(new System.Drawing.Rectangle(rx - vx, ry - vy, rw, rh), baseline.PixelFormat);
            double frac = DesktopOps.DiffFraction(baseCrop, cur);
            if (frac < minFrac)
                throw new InvalidOperationException($"checkpoint failed: region({rx},{ry},{rw}x{rh}) changed fraction {frac:F4} < {minFrac}");
        }
    }

    /// <summary>Dry-run one step: move the cursor along the intended geometry
    /// but never press a button or a key. Returns a note for the step report.</summary>
    private static string DryRunStep(JsonObject stepObj, string doAction)
    {
        switch (doAction)
        {
            case "path":
            {
                // A pressure-carrying path would DRAW with the pen; in
                // dry-run it must only trace, so strip the pressure keys and
                // let it run as a plain mouse path.
                var sub = SubRequest(stepObj);
                bool hadPressure = sub.Remove("pressureProfile") | sub.Remove("peakPressure") | sub.Remove("pressure");
                if (sub["points"] is JsonArray dpts)
                {
                    var stripped = new JsonArray();
                    foreach (var dp in dpts)
                    {
                        if (dp is JsonArray dpa && dpa.Count >= 2)
                        {
                            if (dpa.Count >= 3) hadPressure = true;
                            stripped.Add(new JsonArray(dpa[0]!.GetValue<int>(), dpa[1]!.GetValue<int>()));
                        }
                    }
                    sub["points"] = stripped;
                }
                DispatchDesktop("path", sub);
                return hadPressure
                    ? "path traced with the mouse (pen pressure NOT applied in dry-run)"
                    : "path traced (a path step presses nothing)";
            }
            case "pen-stroke":
            case "pen-down":
            case "pen-move":
            case "pen-up":
                return "skipped in dry-run (a pen step would draw)";
            case "raw":
            {
                if (stepObj["events"] is not JsonArray evs) return "skipped in dry-run (no events)";
                var kept = new JsonArray();
                foreach (var node in evs)
                {
                    if (node is not JsonObject o) continue;
                    if (o["kind"]?.GetValue<string>() != "mouse") continue;
                    uint flags = (uint)(o["flags"]?.GetValue<int>() ?? 0);
                    // Keep pure moves (MOVE bit set, no button/wheel bits).
                    if ((flags & 0x0001) != 0 && (flags & 0x19FE) == 0) kept.Add(o.DeepClone());
                }
                if (kept.Count > 0) DispatchDesktop("raw", new JsonObject { ["events"] = kept });
                return $"kept {kept.Count}/{evs.Count} move-only events";
            }
            case "click":
            case "drag":
            case "scroll":
            case "move":
            {
                if (stepObj["x"] != null && stepObj["y"] != null)
                {
                    DesktopOps.MoveMouse(stepObj["x"]!.GetValue<int>(), stepObj["y"]!.GetValue<int>());
                    return "cursor moved to the target; the press was simulated";
                }
                if (doAction == "drag" && stepObj["x1"] != null && stepObj["y1"] != null)
                {
                    DesktopOps.MoveMouse(stepObj["x1"]!.GetValue<int>(), stepObj["y1"]!.GetValue<int>());
                    return "cursor moved to the drag start; the drag was simulated";
                }
                return "skipped in dry-run (element target cannot be traced safely)";
            }
            case "focus":
            case "screenshot":
            case "snapshot":
            case "pixel":
            case "histogram":
            case "windows":
            case "monitors":
                DispatchDesktop(doAction, SubRequest(stepObj));
                return "executed in dry-run (read-only / focus)";
            default:
                return "skipped in dry-run";
        }
    }

    private static void CollectReceiptPoints(JsonObject stepObj, string doAction, List<(int X, int Y)> pts)
    {
        if ((doAction == "path" || doAction == "pen-stroke") && stepObj["points"] is JsonArray arr)
        {
            foreach (var pt in arr)
                if (pt is JsonArray xy && xy.Count >= 2) pts.Add((xy[0]!.GetValue<int>(), xy[1]!.GetValue<int>()));
        }
        else if (doAction == "click" && stepObj["x"] != null && stepObj["y"] != null)
        {
            pts.Add((stepObj["x"]!.GetValue<int>(), stepObj["y"]!.GetValue<int>()));
        }
        else if (doAction == "drag")
        {
            if (stepObj["x1"] != null && stepObj["y1"] != null) pts.Add((stepObj["x1"]!.GetValue<int>(), stepObj["y1"]!.GetValue<int>()));
            if (stepObj["x2"] != null && stepObj["y2"] != null) pts.Add((stepObj["x2"]!.GetValue<int>(), stepObj["y2"]!.GetValue<int>()));
        }
    }

    /// <summary>Execute a batch of steps server-side with precise timing.
    /// Each step: {"do":"<action>", ...params of that action..., "delay": ms to wait before the step}.
    /// A step may also carry "precond" (condition object waited on BEFORE the
    /// step runs) and "expect" (condition object waited on AFTER it runs), with
    /// optional "precondTimeoutMs" (default 3000) / "expectTimeoutMs" (default
    /// 5000). Conditions understand process/window/uiaText plus pixel and
    /// regionDominant screen checks. A {"do":"checkpoint", ...} step verifies
    /// state (including change vs the sequence-start baseline) and aborts the
    /// sequence when it does not hold.
    /// Options on the sequence request: "dryRun" (trace geometry, press
    /// nothing), "guardHwnd" (abort if that window loses the foreground),
    /// "receipt" (default true: attach a cropped screenshot of the drawn area).
    /// On a precond/expect timeout the result also carries "failedCondition"
    /// (which wait, its timeout, the condition, the last observed state), so
    /// the timed-out condition is readable without parsing the error text.</summary>
    private static JsonObject RunSequence(JsonArray steps, bool dryRun, long guardHwnd, bool wantReceipt, bool inline, JsonObject request)
    {
        // SPEC-3: validate every step's waitPolicy before any step runs (and
        // before any subscription exists). A policy belongs on individual
        // steps, never on the sequence request itself, never on choose, and
        // only on steps that actually wait (precond and/or expect).
        if (request.ContainsKey("waitPolicy"))
            throw new AgentError("BAD_ARGUMENT", "waitPolicy belongs on individual steps, not on the sequence request");
        foreach (var sn in steps)
        {
            if (sn is not JsonObject so || !so.ContainsKey("waitPolicy")) continue;
            if (so["do"]?.GetValue<string>() == "choose" || so.ContainsKey("cases"))
                throw new AgentError("BAD_ARGUMENT", "waitPolicy is not supported on choose steps");
            bool hasPre = so["precond"] is JsonObject, hasExp = so["expect"] is JsonObject;
            if (!hasPre && !hasExp)
                throw new AgentError("BAD_ARGUMENT", "waitPolicy requires a precond or an expect condition on the same step");
            if (hasPre) ParseWaitPolicy(so["waitPolicy"], so, "precondTimeoutMs", 3000, out _);
            if (hasExp) ParseWaitPolicy(so["waitPolicy"], so, "expectTimeoutMs", 5000, out _);
        }
        Dictionary<int, LocalChoice>? programs = null;
        JsonArray? decisions = null;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject obj || obj["do"]?.GetValue<string>() != "choose") continue;
            var program = ParseChoice(obj, true);
            if (!dryRun && program.NeedsTarget && (guardHwnd == 0 ||
                request["hwnd"] is JsonNode bound && bound.GetValue<long>() != guardHwnd))
                throw new AgentError("BAD_ARGUMENT", "input choices require one bound foreground hwnd");
            (programs ??= new()).Add(i, program);
        }
        var report = new JsonArray();
        var total = System.Diagnostics.Stopwatch.StartNew();
        int executed = 0;
        string? failedError = null;
        string? failedCode = null;
        JsonObject? failedCondition = null;
        int[]? failedRect = null;
        int failedAt = -1;

        var (vx, vy, vw, vh) = DesktopOps.VirtualScreenRect();
        bool needBaseline = steps.Any(s => s is JsonObject o &&
            o["do"]?.GetValue<string>() == "checkpoint" &&
            (o.ContainsKey("pixelChanged") || o.ContainsKey("regionChanged")));
        System.Drawing.Bitmap? baseline = needBaseline ? DesktopOps.CaptureBitmap(vx, vy, vw, vh) : null;
        var receiptPts = new List<(int X, int Y)>();

        try
        {
            for (int i = 0; i < steps.Count; i++)
            {
                var stepObj = steps[i] as JsonObject ?? new JsonObject();
                string doAction = stepObj["do"]?.GetValue<string>() ?? "";
                int delay = stepObj["delay"]?.GetValue<int>() ?? 0;
                if (delay > 0) DesktopOps.PreciseWait(delay);
                double startMs = total.Elapsed.TotalMilliseconds;
                var stepSw = System.Diagnostics.Stopwatch.StartNew();
                string? note = null;
                JsonObject? stepWaits = null;
                try
                {
                    if (guardHwnd != 0 && NativeMethods.GetForegroundWindow().ToInt64() != guardHwnd)
                        throw new InvalidOperationException($"foreground stolen: bound hwnd {guardHwnd} is no longer in front; sequence aborted before step {i} ('{doAction}')");
                    bool choosing = doAction == "choose";
                    if (choosing)
                    {
                        var program = programs![i];
                        int match = SelectCase(program, guardHwnd, false, out _);
                        stepObj = program.Cases[match].Step!;
                        doAction = stepObj["do"]!.GetValue<string>();
                        (decisions ??= new()).Add(new JsonObject { ["i"] = i, ["matched"] = match });
                    }
                    if (doAction is "sequence" or "step" or "stop-server" or "ping" or "status")
                        throw new InvalidOperationException($"action '{doAction}' is not allowed inside a sequence");
                    if (choosing && (dryRun || doAction == "noop"))
                    {
                        note = dryRun ? "choice preview only" : "no action requested";
                    }
                    else if (doAction == "checkpoint")
                    {
                        EvaluateCheckpoint(stepObj, baseline, vx, vy);
                        note = "checkpoint passed";
                    }
                    else if (dryRun)
                    {
                        note = DryRunStep(stepObj, doAction);
                    }
                    else
                    {
                        // Precondition: wait for the desktop to be in the expected
                        // state BEFORE acting, instead of fixed sleeps and blind clicks.
                        if (stepObj["precond"] is JsonObject pre)
                        {
                            int preTmo = stepObj["precondTimeoutMs"]?.GetValue<int>() ?? 3000;
                            bool preMet;
                            string preObs;
                            if (stepObj.ContainsKey("waitPolicy"))
                            {
                                var prePolicy = ParseWaitPolicy(stepObj["waitPolicy"], stepObj, "precondTimeoutMs", 3000, out preTmo);
                                preMet = WaitForCondition(pre, preTmo, prePolicy, standalone: false, out preObs, out var preStats);
                                (stepWaits ??= new JsonObject())["precond"] = preStats;
                            }
                            else preMet = WaitForCondition(pre, preTmo, out preObs);
                            if (!preMet)
                                throw new SequenceStepError("PRECOND_FAILED", $"precondition not met within {preTmo}ms: {pre.ToJsonString()} (observed: {preObs})", CondRect(pre),
                                    SequenceOutcome.ConditionTrace("precond", preTmo, pre, preObs));
                        }
                        if (choosing)
                        {
                            LeaseGate(request, doAction);
                            CheckChoiceTarget(guardHwnd);
                            if (stepObj.ContainsKey("element") && UiaOps.CacheHwnd != guardHwnd)
                                throw new AgentError("WINDOW_MISMATCH", "choice element belongs to another snapshot window");
                        }
                        DispatchDesktop(doAction, SubRequest(stepObj));
                        // v1.5 "settle": wait until the screen stops changing after the
                        // step (number = ms of stillness on the foreground window, or
                        // {"rect":[x,y,w,h],"stableMs":..,"timeoutMs":..}).
                        if (stepObj["settle"] is JsonNode st)
                        {
                            var sreq = new JsonObject { ["action"] = "wait-stable" };
                            if (st is JsonObject so) { foreach (var kv in so) sreq[kv.Key] = kv.Value?.DeepClone(); }
                            else sreq["stableMs"] = st.GetValue<int>();
                            if (sreq["rect"] == null)
                            {
                                IntPtr fgw = NativeMethods.GetForegroundWindow();
                                if (fgw != IntPtr.Zero && NativeMethods.GetWindowRect(fgw, out var frc) && frc.Width > 0)
                                    sreq["rect"] = new JsonArray(frc.Left, frc.Top, frc.Width, frc.Height);
                            }
                            try { DispatchDesktop("wait-stable", sreq); }
                            catch (AgentError ae) { throw new SequenceStepError("SETTLE_TIMEOUT", ae.Message, sreq["rect"]); }
                        }
                        // Expectation: the step only counts as done once its observable
                        // effect actually arrived.
                        if (stepObj["expect"] is JsonObject exp)
                        {
                            int expTmo = stepObj["expectTimeoutMs"]?.GetValue<int>() ?? 5000;
                            bool expMet;
                            string expObs;
                            if (stepObj.ContainsKey("waitPolicy"))
                            {
                                var expPolicy = ParseWaitPolicy(stepObj["waitPolicy"], stepObj, "expectTimeoutMs", 5000, out expTmo);
                                expMet = WaitForCondition(exp, expTmo, expPolicy, standalone: false, out expObs, out var expStats);
                                (stepWaits ??= new JsonObject())["expect"] = expStats;
                            }
                            else expMet = WaitForCondition(exp, expTmo, out expObs);
                            if (!expMet)
                                throw new SequenceStepError("EXPECT_FAILED", $"expectation not met within {expTmo}ms: {exp.ToJsonString()} (observed: {expObs})", CondRect(exp),
                                    SequenceOutcome.ConditionTrace("expect", expTmo, exp, expObs));
                        }
                        CollectReceiptPoints(stepObj, doAction, receiptPts);
                    }
                    executed++;
                }
                catch (Exception ex)
                {
                    failedAt = i;
                    failedError = ex.Message;
                    failedCode = ex is SequenceStepError se ? se.Code
                               : ex is AgentError ae2 ? ae2.Code
                               : doAction == "checkpoint" ? "CHECKPOINT_FAILED" : "STEP_FAILED";
                    if (ex is SequenceStepError seInfo) failedCondition = seInfo.Info;
                    failedRect = ex is SequenceStepError se2 ? se2.Rect : doAction == "checkpoint" ? CondRect(stepObj) : null;
                    stepSw.Stop();
                    var failEntry = new JsonObject
                    {
                        ["i"] = i, ["do"] = doAction, ["startMs"] = Math.Round(startMs, 2),
                        ["durationMs"] = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                        ["ok"] = false, ["error"] = ex.Message,
                    };
                    if (stepWaits != null) failEntry["waits"] = stepWaits;
                    report.Add(failEntry);
                    break;
                }
                stepSw.Stop();
                var entry = new JsonObject
                {
                    ["i"] = i, ["do"] = doAction, ["startMs"] = Math.Round(startMs, 2),
                    ["durationMs"] = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                    ["ok"] = true,
                };
                if (note != null) entry["note"] = note;
                if (stepWaits != null) entry["waits"] = stepWaits;
                report.Add(entry);
            }
        }
        finally { baseline?.Dispose(); }
        total.Stop();
        // Safety net: a sequence that dies mid pen-stroke sequence (pen-down
        // in one step, pen-up in a later one) must not leave the pen pressed
        // against the canvas forever.
        if (failedError != null && PenOps.IsDown)
        {
            try { PenOps.ForceUp(NativeMethods.GetForegroundWindow()); } catch { /* best effort */ }
            failedError += " (pen was down; force-released)";
        }
        Log("sequence", $"steps={steps.Count} executed={executed} totalMs={total.ElapsedMilliseconds:F1}" + (dryRun ? " (dry-run)" : "") + (failedError != null ? $" FAILED at {failedAt}: {failedError}" : ""), failedError == null, failedError);
        var result = new JsonObject
        {
            ["steps"] = report,
            ["executed"] = executed,
            ["totalMs"] = Math.Round(total.Elapsed.TotalMilliseconds, 2),
        };
        if (dryRun) result["dryRun"] = true;
        if (decisions != null) result["choices"] = decisions;
        if (failedError != null)
        {
            result["failedAt"] = failedAt; result["error"] = failedError; result["code"] = failedCode;
            if (failedCondition != null) result["failedCondition"] = failedCondition;
            // v1.5: images only on failure -- a small evidence crop of where the
            // check looked (or the foreground window), so the caller can see what
            // went wrong without a separate full-screen round trip.
            if (!dryRun && ObserveOps.FailShot(ShotsDir, failedRect) is string fp)
            {
                result["failShot"] = fp;
                if (inline)   // 1.7.1: the evidence image itself, Base64 (small half-scale JPG)
                    try { var fb = File.ReadAllBytes(fp); if (fb.Length <= InlineImage.MaxBytes) InlineImage.AddTo(result, fb, "jpg", "failShotImage"); }
                    catch { /* evidence is best effort */ }
            }
        }
        // Receipt: a tight crop around everything the sequence touched, so the
        // caller can verify the outcome without a full screenshot round trip.
        if (wantReceipt && !dryRun && receiptPts.Count > 0)
        {
            try
            {
                int pad = 24;
                int bx = Math.Max(vx, receiptPts.Min(p => p.X) - pad), by = Math.Max(vy, receiptPts.Min(p => p.Y) - pad);
                int ex2 = Math.Min(vx + vw, receiptPts.Max(p => p.X) + pad), ey2 = Math.Min(vy + vh, receiptPts.Max(p => p.Y) + pad);
                if (ex2 - bx >= 4 && ey2 - by >= 4)
                {
                    // inline (1.7.1): JPEG q80 instead of PNG, still saved, bytes in the response
                    var shot = inline
                        ? DesktopOps.CaptureScreenshot(bx, by, ex2 - bx, ey2 - by, null, ShotsDir, "jpg", 80, 1.0, true, true)
                        : DesktopOps.CaptureScreenshot(bx, by, ex2 - bx, ey2 - by, null, ShotsDir);
                    var rc = new JsonObject
                    {
                        ["path"] = shot.Path, ["x"] = bx, ["y"] = by,
                        ["width"] = ex2 - bx, ["height"] = ey2 - by,
                    };
                    if (inline && shot.Data is byte[] rb && rb.Length <= InlineImage.MaxBytes) InlineImage.AddTo(rc, rb, shot.Format);
                    result["receipt"] = rc;
                }
            }
            catch { /* a receipt must never fail the sequence */ }
        }
        return result;
    }

    private static int Req2(JsonObject req, string key) =>
        req[key]?.GetValue<int>() ?? throw new InvalidOperationException($"missing parameter '{key}'");

    /// <summary>Window the synthetic pen addresses: the bound --hwnd when
    /// given (HwndBindGate has already verified it is the foreground),
    /// otherwise the current foreground window.</summary>
    private static IntPtr PenTarget(JsonObject req) =>
        req["hwnd"] != null ? new IntPtr(req["hwnd"]!.GetValue<long>()) : NativeMethods.GetForegroundWindow();

    private static void WriteJson(HttpListenerContext ctx, int status, JsonObject payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.Close();
    }
}

/// <summary>v1.5: a sequence step failure with a code and the screen rect the
/// failed check was about (for the failure evidence image).</summary>
internal sealed class SequenceStepError : Exception
{
    public string Code { get; }
    public int[]? Rect { get; }
    /// <summary>Optional structured detail about the failure (for condition
    /// waits: the failedCondition trace built by SequenceOutcome).</summary>
    public JsonObject? Info { get; }
    public SequenceStepError(string code, string message, JsonNode? rect) : base(message)
    {
        Code = code;
        Rect = rect is JsonArray a && a.Count == 4 ? a.Select(v => v!.GetValue<int>()).ToArray() : null;
    }
    public SequenceStepError(string code, string message, int[]? rect, JsonObject? info = null) : base(message)
    { Code = code; Rect = rect; Info = info; }
}

/// <summary>A failure with a stable machine-readable code (v1.4). The server
/// returns it as {"ok":false,"error":..,"code":..,"hint":..,"detail":{..}} so an
/// agent can branch on the code instead of parsing English text.</summary>
internal sealed class AgentError : Exception
{
    public string Code { get; }
    public string? Hint { get; }
    public JsonObject? Detail { get; }
    public AgentError(string code, string message, string? hint = null, JsonObject? detail = null) : base(message)
    { Code = code; Hint = hint; Detail = detail; }
}
