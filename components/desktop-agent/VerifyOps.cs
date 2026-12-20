using System.Text.Json.Nodes;
using System.Windows.Automation;

namespace DesktopAgent;

/// <summary>The `verify` action's UIA layer: a deep walk in the LinkOps
/// style (CacheRequest + ControlViewWalker, depth 40, 20,000-node cap,
/// Current reads for pattern values) that records a flat element list
/// plus scan completeness, the optional persisted-reload Invoke, the
/// timeout re-evaluation loop, and the evidence store (last 8 walks,
/// keyed by evidenceId, for appeared-since baselines). All judgement
/// lives in VerifyCore; the re-observation strategy (how the loop
/// waits between walks) lives in ReobsCore — this class only sleeps
/// or signal-waits as the parsed strategy says.</summary>
internal static class VerifyOps
{
    private const int MaxDepth = 40;
    private const int NodeCap = 20000;

    private static readonly object Gate = new();
    private static int counter;
    private static readonly Queue<string> Order = new();
    private static readonly Dictionary<string, HashSet<string>> Evidence = new();

    /// <summary>What a verify run actually used, keyed by evidenceId
    /// for the journal: the strategy and interval in force (history
    /// may have picked the interval, so the request alone cannot
    /// prove it) and the caller's environment class. Capped FIFO.</summary>
    public sealed record RunInfo(string Applied, string? Env);
    private static readonly Dictionary<string, RunInfo> Runs = new();
    private static readonly Queue<string> RunOrder = new();

    public static RunInfo? TryRunInfo(string evidenceId)
    {
        lock (Gate) return Runs.TryGetValue(evidenceId, out var r) ? r : null;
    }

    private static void RegisterRun(string evidenceId, string applied, string? env)
    {
        lock (Gate)
        {
            Runs[evidenceId] = new RunInfo(applied, env);
            RunOrder.Enqueue(evidenceId);
            while (RunOrder.Count > 64) Runs.Remove(RunOrder.Dequeue());
        }
    }

    private sealed record WalkResult(List<VerifyCore.Element> Elements, List<AutomationElement> Live,
        VerifyCore.Scan Scan, string WindowName);

    public static JsonObject Verify(IntPtr hwnd, JsonObject req) => VerifyImpl(hwnd, req);

    /// <summary>The pinned path for transaction-internal verifies
    /// (CEREBELLUM-LEARN §3 exclusion): any "reobs" key is stripped
    /// before parsing, so a transaction's pre/postconditions always
    /// re-observe with the standing 250 ms behaviour no matter what
    /// the outer request carried.</summary>
    public static JsonObject VerifyPinned(IntPtr hwnd, JsonObject req)
    {
        var clone = (JsonObject)req.DeepClone();
        clone.Remove("reobs");
        return VerifyImpl(hwnd, clone);
    }

    private static JsonObject VerifyImpl(IntPtr hwnd, JsonObject req)
    {
        var (parsed, err) = VerifyCore.Parse(req);
        if (err != null) throw new AgentError("BAD_ARGUMENT", err, "capabilities --command verify");
        var p = parsed!;
        // Re-observation strategy: the wait between walks. "history"
        // resolves its interval ONCE, at request start, from the
        // journal samples for the caller's environment class.
        string strategy = p.ReobsStrategy;
        int intervalMs = p.ReobsIntervalMs;
        if (strategy == "history")
            intervalMs = ReobsCore.PickInterval(JournalOps.VerifyPassSamples(JournalCore.CtxOf(req).Env));
        int scans = 0, wakes = 0;
        SnapshotSignal? signal = null;
        if (strategy is "signal" or "history")
        {
            signal = new SnapshotSignal();
            signal.Listen(hwnd);
        }
        try
        {
        bool reloadDone = false;
        var deadline = DateTime.UtcNow.AddMilliseconds(p.TimeoutMs);
        while (true)
        {
            var walk = Walk(hwnd); scans++;
            // persisted: at most one reload Invoke per request, then a fresh walk.
            var reloadChecks = p.Checks.Where(c => c.Kind == "persisted" && c.Raw["reload"] != null).ToList();
            if (!reloadDone && reloadChecks.Count > 0)
            {
                reloadDone = true;
                bool invoked = false;
                foreach (var c in reloadChecks)
                {
                    VerifyCore.ParseNestedSelector(c.Raw["reload"], out var sel, "reload");
                    int idx = walk.Elements.FindIndex(e => sel.Matches(e));
                    if (idx >= 0)
                    {
                        try
                        {
                            if (walk.Live[idx].TryGetCurrentPattern(InvokePattern.Pattern, out var ip))
                            { ((InvokePattern)ip).Invoke(); invoked = true; }
                        }
                        catch { /* a failed Invoke leaves the re-walk to judge the old value */ }
                    }
                }
                if (invoked) { Thread.Sleep(300); walk = Walk(hwnd); scans++; }
            }
            string evidenceId = StoreEvidence(walk.Elements);
            var results = VerifyCore.Evaluate(walk.Elements, walk.Scan, p.Checks, LookupBaseline, walk.WindowName);
            var overall = VerifyCore.Overall(results);
            bool timedOut = false;
            if (overall == VerifyCore.Verdict.Pass || p.TimeoutMs == 0) { /* done */ }
            else if (DateTime.UtcNow >= deadline) timedOut = p.TimeoutMs > 0;
            else
            {
                // The strategy decides only HOW the wait passes; the
                // stopping rule (pass, or the deadline) is common to
                // all four, so a comparison measures timing alone.
                switch (strategy)
                {
                    case "fixed":
                        Thread.Sleep(intervalMs);
                        break;
                    case "signal":
                    case "history":
                        if (signal != null && signal.WakeHandle.WaitOne(intervalMs))
                        {
                            wakes++;
                            Thread.Sleep(16); // coalesce a notification storm into one re-walk
                        }
                        break;
                    default: // current
                        Thread.Sleep(ReobsCore.CurrentIntervalMs);
                        break;
                }
                continue;
            }
            if (timedOut && overall == VerifyCore.Verdict.Pass) timedOut = false;
            var data = VerifyCore.BuildResponse(walk.Elements, results, p.Detail, evidenceId, timedOut && p.TimeoutMs > 0 && overall != VerifyCore.Verdict.Pass);
            if (p.ReobsPresent)
                data["reobs"] = new JsonObject
                {
                    ["strategy"] = strategy, ["intervalMs"] = intervalMs,
                    ["scans"] = scans, ["signalWakes"] = wakes,
                };
            RegisterRun(evidenceId, $"reobs:{strategy}/{intervalMs} scans:{scans}", JournalCore.CtxOf(req).Env);
            return data;
        }
        }
        finally { signal?.Dispose(); }
    }

    private static HashSet<string>? LookupBaseline(string id)
    {
        lock (Gate) return Evidence.TryGetValue(id, out var s) ? s : null;
    }

    private static string StoreEvidence(List<VerifyCore.Element> els)
    {
        lock (Gate)
        {
            string id = "v" + (++counter);
            Evidence[id] = els.Select(e => e.Key).ToHashSet();
            Order.Enqueue(id);
            while (Order.Count > 8) Evidence.Remove(Order.Dequeue());
            return id;
        }
    }

    private static WalkResult Walk(IntPtr hwnd)
    {
        var rootEl = AutomationElement.FromHandle(hwnd)
            ?? throw new InvalidOperationException("UI Automation could not attach to the window");
        var cache = new CacheRequest { TreeScope = TreeScope.Element };
        foreach (var prop in new[]
        {
            AutomationElement.ControlTypeProperty, AutomationElement.NameProperty,
            AutomationElement.AutomationIdProperty, AutomationElement.IsEnabledProperty,
        }) cache.Add(prop);
        using var activation = cache.Activate();

        var elements = new List<VerifyCore.Element>();
        var live = new List<AutomationElement>();
        int visited = 0;
        string? incomplete = null;

        void WalkEl(AutomationElement el, int depth, string path, string parentPath)
        {
            if (visited >= NodeCap) { incomplete ??= "node-limit"; return; }
            visited++;
            string type = "", name = "", aid = "";
            bool enabled = true;
            try { type = el.Cached.ControlType.ProgrammaticName.Replace("ControlType.", ""); } catch { }
            try { name = el.Cached.Name ?? ""; } catch { }
            try { aid = el.Cached.AutomationId ?? ""; } catch { }
            try { enabled = el.Cached.IsEnabled; } catch { }
            string? value = null, href = null, toggle = null, expand = null;
            bool? selected = null;
            try
            {
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)) value = ((ValuePattern)vp).Current.Value;
            }
            catch { }
            if (type.Equals("Hyperlink", StringComparison.OrdinalIgnoreCase)) href = value;
            try
            {
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)) toggle = ((TogglePattern)tp).Current.ToggleState.ToString();
            }
            catch { }
            try
            {
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp)) selected = ((SelectionItemPattern)sp).Current.IsSelected;
            }
            catch { }
            try
            {
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep)) expand = ((ExpandCollapsePattern)ep).Current.ExpandCollapseState.ToString();
            }
            catch { }
            elements.Add(new VerifyCore.Element(path, parentPath, type, name, aid, value, href, toggle, selected, enabled, expand));
            live.Add(el);

            var walker = TreeWalker.ControlViewWalker;
            AutomationElement? child = null;
            try { child = walker.GetFirstChild(el, cache); }
            catch { incomplete ??= "enumeration-error"; }
            if (child == null) return;
            if (depth >= MaxDepth) { incomplete ??= "depth-limit"; return; }
            int idx = 0;
            while (child != null)
            {
                WalkEl(child, depth + 1, path.Length == 0 ? idx.ToString() : $"{path}/{idx}", path);
                if (visited >= NodeCap) { incomplete ??= "node-limit"; return; }
                AutomationElement? next = null;
                try { next = walker.GetNextSibling(child, cache); }
                catch { incomplete ??= "enumeration-error"; }
                child = next; idx++;
            }
        }
        WalkEl(rootEl, 0, "", "");
        // Assign occurrence indexes (identity keys for appeared-since).
        var seen = new Dictionary<string, int>();
        for (int i = 0; i < elements.Count; i++)
        {
            var e = elements[i];
            string k = e.Type + "|" + e.Aid + "|" + e.Name;
            seen.TryGetValue(k, out int n);
            if (n > 0) elements[i] = e with { Occurrence = n };
            seen[k] = n + 1;
        }
        string winName = "";
        try { winName = rootEl.Current.Name ?? ""; } catch { }
        return new WalkResult(elements, live, new VerifyCore.Scan(incomplete == null, incomplete), winName);
    }
}
