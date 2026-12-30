using System.Windows.Automation;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>UI Automation snapshot, pruned to interactive/content elements so
/// responses stay small, with compact field names, optional region scoping,
/// and diffing against the previous snapshot of the same window.
/// Element IDs (e1, e2, …) refer to the latest snapshot (full or diff-merged view)
/// and are what click/setvalue accept.</summary>
internal static class UiaOps
{
    private static readonly object Gate = new();
    private static readonly SnapshotDelta Deltas = new();
    /// <summary>Last answer hash per snapshot scope, for skipIfUnchanged polling.</summary>
    internal static readonly UnchangedTracker Unchanged = new();
    private static Dictionary<string, AutomationElement> _cache = new();
    private static Dictionary<string, AutomationElement> _linkCache = new();
    private static long _cacheHwnd;
    // Per-window last snapshot for diff: pathKey -> (id, signature)
    private static readonly Dictionary<long, Dictionary<string, (string id, string sig)>> _lastByWindow = new();

    // Patterns that make an element actionable, with short codes for output.
    private static readonly (AutomationPattern pattern, string code)[] ActionPatterns =
    {
        (InvokePattern.Pattern, "invoke"),
        (ValuePattern.Pattern, "value"),
        (TogglePattern.Pattern, "toggle"),
        (SelectionItemPattern.Pattern, "select"),
        (ExpandCollapsePattern.Pattern, "expand"),
        (RangeValuePattern.Pattern, "range"),
        (ScrollItemPattern.Pattern, "scrollitem"),
    };

    private static readonly AutomationPattern[] InfoPatterns =
    {
        InvokePattern.Pattern, ValuePattern.Pattern, TogglePattern.Pattern,
        SelectionItemPattern.Pattern, ExpandCollapsePattern.Pattern,
        RangeValuePattern.Pattern, ScrollItemPattern.Pattern, TextPattern.Pattern,
        WindowPattern.Pattern, SelectionPattern.Pattern, GridPattern.Pattern,
        TablePattern.Pattern, ScrollPattern.Pattern, TransformPattern.Pattern,
    };

    // Control types whose named instances carry information even without patterns.
    private static readonly HashSet<string> ContentTypes = new(StringComparer.Ordinal)
    {
        "Text", "Edit", "Document", "Header", "HeaderItem", "DataItem", "ListItem",
        "TreeItem", "MenuItem", "TabItem", "Hyperlink", "Image", "Custom",
    };

    private sealed class Node
    {
        public required AutomationElement El;
        public List<Node> Children = new();
        public string Type = "?";
        public string Name = "";
        public string Aid = "";
        public System.Windows.Rect Rect = System.Windows.Rect.Empty;
        public bool Enabled = true, Offscreen, Focused, Focusable;
        public List<string> Patterns = new();
        public string Value = "";
        public string? LongValue;
        public string Toggle = "";
        public string? Expansion;
        public double? Range;
        public bool Selected;
        public bool Interesting;
    }

    public sealed class SnapshotResult
    {
        public required Dictionary<string, object> Window { get; init; }
        public required List<Dictionary<string, object>> Elements { get; init; }
        public List<Dictionary<string, object>>? Changed { get; init; }
        public List<Dictionary<string, object>>? Removed { get; init; }
        public required bool IsDiff { get; init; }
        public required int RawCount { get; init; }
        public required bool Truncated { get; init; }
    }

    /// <summary>Bounded breadth-first search: does any element in the window
    /// carry a Name containing the text? Used for sequence expect/precond
    /// conditions. Read-only; capped so it stays cheap on large trees.</summary>
    public static bool ContainsText(IntPtr hwnd, string text)
    {
        var names = new CacheRequest { TreeScope = TreeScope.Element };
        names.Add(AutomationElement.NameProperty);
        using var active = names.Activate();
        var root = AutomationElement.FromHandle(hwnd);
        if (root == null) return false;
        var queue = new Queue<(AutomationElement el, int depth)>();
        queue.Enqueue((root, 0));
        int seen = 0;
        while (queue.Count > 0)
        {
            var (el, depth) = queue.Dequeue();
            if (++seen > 800) break;
            string name = "";
            try { name = el.Cached.Name ?? ""; } catch { try { name = el.Current.Name ?? ""; } catch { } }
            if (name.Length > 0 && name.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
            if (depth >= 12) continue;
            try
            {
                var child = TreeWalker.ControlViewWalker.GetFirstChild(el, names);
                while (child != null && queue.Count + seen < 800)
                {
                    queue.Enqueue((child, depth + 1));
                    child = TreeWalker.ControlViewWalker.GetNextSibling(child, names);
                }
            }
            catch { }
        }
        return false;
    }

    // Fetch one element per navigation call. A subtree request would bypass
    // the traversal limits. Keep live references for subsequent element actions.
    private static CacheRequest DeltaCache()
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element };
        foreach (var property in new[] {
            AutomationElement.ControlTypeProperty, AutomationElement.NameProperty,
            AutomationElement.AutomationIdProperty, AutomationElement.BoundingRectangleProperty,
            AutomationElement.IsEnabledProperty, AutomationElement.IsOffscreenProperty,
            AutomationElement.HasKeyboardFocusProperty, AutomationElement.IsKeyboardFocusableProperty,
            AutomationElement.IsPasswordProperty, TogglePattern.ToggleStateProperty,
            SelectionItemPattern.IsSelectedProperty, ExpandCollapsePattern.ExpandCollapseStateProperty,
            RangeValuePattern.ValueProperty })
            cache.Add(property);
        foreach (var (pattern, _) in ActionPatterns) cache.Add(pattern);
        cache.Add(TextPattern.Pattern);
        return cache;
    }

    private static (Node Root, int Count, bool Truncated) Collect(IntPtr hwnd, int maxDepth, int[]? region, bool delta)
    {
        var cache = delta ? DeltaCache() : null;
        using var activation = cache?.Activate();
        var rootEl = AutomationElement.FromHandle(hwnd)
            ?? throw new InvalidOperationException("UI Automation could not attach to the window");
        int rawCount = 0;
        bool truncated = false;

        Node Build(AutomationElement el, int depth)
        {
            rawCount++;
            var node = new Node { El = el };
            AutomationElement.AutomationElementInformation cur = default;
            bool hasCur;
            try { cur = delta ? el.Cached : el.Current; hasCur = true; } catch { hasCur = false; }
            if (hasCur)
            {
                node.Type = Safe(() => cur.ControlType.ProgrammaticName.Replace("ControlType.", ""), "?");
                node.Name = Safe(() => cur.Name, "") ?? "";
                node.Aid = Safe(() => cur.AutomationId, "") ?? "";
                node.Rect = Safe(() => cur.BoundingRectangle, System.Windows.Rect.Empty);
                node.Enabled = Safe(() => cur.IsEnabled, false);
                node.Offscreen = Safe(() => cur.IsOffscreen, false);
                node.Focused = Safe(() => cur.HasKeyboardFocus, false);
                node.Focusable = Safe(() => cur.IsKeyboardFocusable, false);
            }
            object? valuePattern = null;
            foreach (var (pat, code) in ActionPatterns)
            {
                if (!delta)
                {
                    if (el.TryGetCurrentPattern(pat, out _)) node.Patterns.Add(code);
                    continue;
                }
                if (!el.TryGetCachedPattern(pat, out var pattern)) continue;
                node.Patterns.Add(code);
                switch (pattern)
                {
                    case ValuePattern vp when !Safe(() => cur.IsPassword, true): valuePattern = vp; break;
                    case TogglePattern tp: node.Toggle = tp.Cached.ToggleState.ToString(); break;
                    case SelectionItemPattern sp: node.Selected = sp.Cached.IsSelected; break;
                    case ExpandCollapsePattern ep: node.Expansion = ep.Cached.ExpandCollapseState.ToString(); break;
                    case RangeValuePattern rp: node.Range = rp.Cached.Value; break;
                }
            }
            if (delta ? el.TryGetCachedPattern(TextPattern.Pattern, out _) :
                el.TryGetCurrentPattern(TextPattern.Pattern, out _)) node.Patterns.Add("text");
            // Value is deliberately absent from the cache to skip password fields.
            if (!delta && hasCur && !Safe(() => cur.IsPassword, true)) el.TryGetCurrentPattern(ValuePattern.Pattern, out valuePattern);
            if (valuePattern is ValuePattern value)
            {
                string v = Safe(() => value.Current.Value, "") ?? "";
                node.Value = v.Length > 120 ? v[..120] + "…" : v;
                if (delta && v.Length > 120)
                    node.LongValue = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(v)));
            }
            if (!delta && el.TryGetCurrentPattern(TogglePattern.Pattern, out object toggle))
                node.Toggle = Safe(() => ((TogglePattern)toggle).Current.ToggleState.ToString(), "");
            if (!delta && el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selection))
                node.Selected = Safe(() => ((SelectionItemPattern)selection).Current.IsSelected, false);

            node.Interesting =
                node.Patterns.Count > 0 ||
                (node.Focusable && node.Enabled) ||
                (node.Name.Length > 0 && ContentTypes.Contains(node.Type));

            // WinUI popup hosts (keytip badges, tooltip hosts) flood the tree
            // with transient noise after Alt/menu interactions: prune the subtree.
            if (node.Name == "PopupHost") { node.Interesting = false; return node; }

            if (depth >= maxDepth || rawCount >= 1500)
            {
                if (rawCount >= 1500) truncated = true;
                return node;
            }
            AutomationElement? child = null;
            var walker = TreeWalker.ControlViewWalker;
            try { child = cache == null ? walker.GetFirstChild(el) : walker.GetFirstChild(el, cache); }
            catch (ElementNotAvailableException) { if (delta) truncated = true; }
            while (child != null)
            {
                node.Children.Add(Build(child, depth + 1));
                if (rawCount >= 1500) { truncated = true; break; }
                AutomationElement? next = null;
                try { next = cache == null ? walker.GetNextSibling(child) : walker.GetNextSibling(child, cache); }
                catch (ElementNotAvailableException) { if (delta) truncated = true; }
                child = next;
            }
            return node;
        }

        var root = Build(rootEl, 0);

        bool IntersectsRegion(Node n)
        {
            if (region == null) return true;
            if (n.Rect.IsEmpty) return false;
            var r = new System.Windows.Rect(region[0], region[1], region[2], region[3]);
            return r.IntersectsWith(n.Rect);
        }

        // Bottom-up prune: keep node if interesting (and in region scope) or any child kept.
        bool Keep(Node n, bool isRoot)
        {
            bool anyChildKept = false;
            foreach (var c in n.Children) if (Keep(c, false)) anyChildKept = true;
            n.Interesting = isRoot || anyChildKept || (n.Interesting && IntersectsRegion(n));
            return n.Interesting;
        }
        Keep(root, true);
        return (root, rawCount, truncated);
    }

    /// <summary>The stored mirror of a delta session (no UIA walk), or null.</summary>
    internal static JsonObject? Mirror(IntPtr hwnd, int depth, int max, int[]? region, string session)
    {
        var scope = new SnapshotDelta.Scope(session, hwnd.ToInt64().ToString(), depth, max,
            region == null ? "" : string.Join(",", region));
        lock (Gate) return Deltas.Mirror(scope);
    }

    internal static JsonObject Delta(IntPtr hwnd, int depth, int max, int[]? region, string session, bool reset,
        long? since, SnapshotWait? wait, bool changeList = false)
    {
        var (root, _, truncated) = Collect(hwnd, depth, region, true);
        var items = new List<SnapshotDelta.Item>();
        var controls = new List<AutomationElement>();
        void Visit(Node n, int parent, int level)
        {
            if (items.Count >= max) { truncated = true; return; }
            int index = items.Count;
            var fields = DescribeKept(n, "", "", level);
            fields.Remove("id");
            if (n.LongValue != null) fields["valTruncated"] = true;
            if (n.Focusable) fields["focusable"] = 1;
            if (n.Expansion != null) fields["expand"] = n.Expansion;
            if (n.Range is double value && double.IsFinite(value)) fields["range"] = value;
            string runtime = Safe(() => string.Join(".", n.El.GetRuntimeId()), "");
            items.Add(new(parent, runtime, JsonSerializer.SerializeToNode(fields)!.AsObject(), n.LongValue));
            controls.Add(n.El);
            foreach (var child in n.Children)
                if (child.Interesting) Visit(child, index, level+1);
        }
        Visit(root, -1, 0);
        var scope = new SnapshotDelta.Scope(session, hwnd.ToInt64().ToString(), depth, max,
            region == null ? "" : string.Join(",", region));
        int pid = root.El.Current.ProcessId;
        long started = Safe(() =>
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.StartTime.ToFileTimeUtc();
        }, 0L);
        string instance = $"{pid}/{started}/{items[0].Runtime}";
        lock (Gate)
        {
            var response = Deltas.Apply(scope, instance, items, truncated, reset, out var ids,
                wait?.Base ?? since, wait != null, changeList);
            if (wait != null)
            {
                wait.Observe(response, wait.ElapsedMs);
                if (wait.DelayMs != 0) return response;
            }
            _cache = new(ids.Length);
            for (int i = 0; i < ids.Length; i++) _cache.Add(ids[i], controls[i]);
            _cacheHwnd = hwnd.ToInt64();
            return response;
        }
    }

    public static SnapshotResult Snapshot(IntPtr hwnd, int maxDepth = 10, int maxElements = 300,
                                          int[]? region = null, bool diff = false, bool batchProperties = false)
    {
        (Node Root, int Count, bool Truncated) tree;
        try { tree = Collect(hwnd, maxDepth, region, batchProperties); }
        catch (Exception) when (batchProperties) { tree = Collect(hwnd, maxDepth, region, false); }
        var (root, rawCount, truncated) = tree;
        var rootEl = root.El;

        // Previous snapshot map for this window (IDs are kept stable per path key,
        // so unchanged elements keep their IDs across snapshots).
        long hwndVal = hwnd.ToInt64();
        Dictionary<string, (string id, string sig)>? prevMap;
        lock (Gate) { _lastByWindow.TryGetValue(hwndVal, out prevMap); }
        int freshCounter = 0;
        if (prevMap != null)
            foreach (var v in prevMap.Values)
                if (v.id.StartsWith("e") && int.TryParse(v.id.AsSpan(1), out int num) && num > freshCounter) freshCounter = num;

        // Flatten kept nodes, assign stable IDs and diff path keys.
        var newCache = new Dictionary<string, AutomationElement>();
        var flat = new List<(Node node, Dictionary<string, object> rec, string key, string sig)>();
        int keptCount = 0;
        bool limitHit = false;

        void Flatten(Node n, string parentId, int depth, string parentKey, Dictionary<string, int> siblingCounts)
        {
            if (limitHit) return;
            if (keptCount >= maxElements) { limitHit = true; truncated = true; return; }

            // The root's key must not depend on the window title (it changes as
            // soon as a document is edited), or every descendant key breaks.
            string discrim = depth == 0 ? "root" : (n.Aid.Length > 0 ? n.Aid : (n.Name.Length > 0 ? n.Name : n.Type));
            string baseKey = n.Type + ":" + discrim;
            siblingCounts.TryGetValue(baseKey, out int occ);
            siblingCounts[baseKey] = occ + 1;
            string key = parentKey + "/" + baseKey + "@" + occ;

            string id;
            if (prevMap != null && prevMap.TryGetValue(key, out var oldEntry)) id = oldEntry.id;
            else { freshCounter++; id = "e" + freshCounter; }
            keptCount++;
            newCache[id] = n.El;

            string rStr = n.Rect.IsEmpty ? "-" : $"{(int)n.Rect.X},{(int)n.Rect.Y},{(int)n.Rect.Width},{(int)n.Rect.Height}";
            string sig = string.Join("|", n.Type, n.Name, rStr, n.Enabled ? "1" : "0", n.Value, n.Toggle, n.Selected ? "1" : "0");

            flat.Add((n, DescribeKept(n, id, parentId, depth), key, sig));
            var childCounts = new Dictionary<string, int>();
            foreach (var c in n.Children)
            {
                if (!c.Interesting) continue;
                Flatten(c, id, depth + 1, key, childCounts);
                if (limitHit) return;
            }
        }

        Flatten(root, "", 0, "", new Dictionary<string, int>());

        // Commit cache + diff bookkeeping
        List<Dictionary<string, object>> elements;
        List<Dictionary<string, object>>? changed = null;
        List<Dictionary<string, object>>? removed = null;
        bool isDiff = false;
        lock (Gate)
        {
            _cache = newCache;
            _cacheHwnd = hwndVal;
            var newMap = new Dictionary<string, (string, string)>();
            foreach (var f in flat) newMap[f.key] = (f.rec["id"]!.ToString()!, f.sig);

            if (diff && prevMap != null)
            {
                isDiff = true;
                elements = new List<Dictionary<string, object>>();
                changed = new List<Dictionary<string, object>>();
                removed = new List<Dictionary<string, object>>();
                foreach (var f in flat)
                {
                    if (!prevMap.TryGetValue(f.key, out var old)) elements.Add(f.rec);                    // added
                    else if (old.Item2 != f.sig) { f.rec["changed"] = true; changed.Add(f.rec); }         // changed
                }
                foreach (var kv in prevMap)
                    if (!newMap.ContainsKey(kv.Key))
                        removed.Add(new Dictionary<string, object> { ["wasId"] = kv.Value.Item1, ["key"] = kv.Key });
            }
            else
            {
                elements = flat.Select(f => f.rec).ToList();
            }
            _lastByWindow[hwndVal] = newMap;
        }

        var wr = root.Rect;
        var win = new Dictionary<string, object>
        {
            ["hwnd"] = hwndVal,
            ["name"] = root.Name,
            ["className"] = Safe(() => rootEl.Current.ClassName, ""),
            ["processId"] = Safe(() => rootEl.Current.ProcessId, 0),
            ["x"] = (int)wr.X, ["y"] = (int)wr.Y, ["width"] = (int)wr.Width, ["height"] = (int)wr.Height,
            ["rawElements"] = rawCount,
            ["keptElements"] = flat.Count,
            ["truncated"] = truncated,
            ["diff"] = isDiff,
            ["legend"] = "id, p=parent, t=type, n=name, r=[x,y,w,h], en=0 if disabled, off=1 if offscreen, foc=1 if focused, pat=patterns, val=value, aid=automationId",
            ["note"] = "Element IDs are stable across snapshots of the same window while the element's identity (type/automationId/name path) is unchanged, so IDs from an earlier snapshot remain clickable. Diff mode returns added in elements, changed in changed, removed (previous IDs) in removed; unchanged elements are not re-sent.",
        };
        return new SnapshotResult
        {
            Window = win,
            Elements = elements,
            Changed = changed,
            Removed = removed,
            IsDiff = isDiff,
            RawCount = rawCount,
            Truncated = truncated,
        };
    }

    private static Dictionary<string, object> DescribeKept(Node n, string id, string parentId, int depth)
    {
        var d = new Dictionary<string, object>
        {
            ["id"] = id,
            ["t"] = n.Type,
            ["r"] = n.Rect.IsEmpty ? Array.Empty<int>() : new[] { (int)n.Rect.X, (int)n.Rect.Y, (int)n.Rect.Width, (int)n.Rect.Height },
        };
        if (parentId.Length > 0) d["p"] = parentId;
        if (depth > 0) d["d"] = depth;
        if (n.Name.Length > 0) d["n"] = n.Name;
        if (n.Aid.Length > 0) d["aid"] = n.Aid;
        if (!n.Enabled) d["en"] = 0;
        if (n.Offscreen) d["off"] = 1;
        if (n.Focused) d["foc"] = 1;
        if (n.Patterns.Count > 0) d["pat"] = n.Patterns;
        if (n.Value.Length > 0) d["val"] = n.Value;
        if (n.Toggle.Length > 0) d["tog"] = n.Toggle;
        if (n.Selected) d["sel"] = 1;
        return d;
    }

    private static T Safe<T>(Func<T> f, T fallback)
    {
        try { return f(); } catch { return fallback; }
    }

    /// <summary>Register the elements a `links` call kept under fresh
    /// l-ids (l1, l2, ...), replacing the previous links result. Links ids
    /// live in their own cache, so a snapshot does not invalidate them and
    /// a links call does not invalidate snapshot ids; each set is refreshed
    /// by repeating its own call.</summary>
    public static IReadOnlyList<string> RegisterLinks(IReadOnlyList<AutomationElement> elements)
    {
        var ids = new List<string>(elements.Count);
        var cache = new Dictionary<string, AutomationElement>(elements.Count);
        for (int i = 0; i < elements.Count; i++)
        {
            string id = "l" + (i + 1);
            cache[id] = elements[i];
            ids.Add(id);
        }
        lock (Gate) { _linkCache = cache; }
        return ids;
    }

    public static AutomationElement GetElement(string id)
    {
        lock (Gate)
        {
            if (_cache.TryGetValue(id, out var el)) return el;
            if (_linkCache.TryGetValue(id, out var lel)) return lel;
        }
        throw new InvalidOperationException($"unknown element id '{id}' — take a snapshot or run links first (IDs are refreshed by each snapshot / links call)");
    }

    /// <summary>Click an element: prefer semantic patterns, fall back to a
    /// coordinate click at its clickable point / rectangle center.</summary>
    // Select only a unique visible tab in a fresh, bounded traversal.
    // No cached element ID, InvokePattern or coordinate fallback.
    internal static JsonObject SelectTab(long hwnd, string name)
    {
        if (hwnd <= 0 || NativeMethods.GetForegroundWindow().ToInt64() != hwnd ||
            string.IsNullOrWhiteSpace(name) || name.Length > 200)
            throw new AgentError("BAD_ARGUMENT", "selectTab needs foreground tabHwnd and exact name");
        var (root, _, truncated) = Collect((nint)hwnd, 12, null, true);
        var matches = new List<AutomationElement>();
        void Visit(Node node)
        {
            if (node.Type == "TabItem" && node.Enabled && !node.Offscreen && node.Name == name)
                matches.Add(node.El);
            foreach (var child in node.Children) Visit(child);
        }
        Visit(root);
        if (truncated || matches.Count != 1)
            throw new AgentError("BAD_ARGUMENT", "expected one visible tab in a complete snapshot");
        var el = matches[0];
        if (!el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) ||
            el.Current.ControlType != ControlType.TabItem || el.Current.Name != name ||
            el.Current.IsOffscreen || !el.Current.IsEnabled || NativeMethods.GetForegroundWindow().ToInt64() != hwnd)
            throw new AgentError("WINDOW_MISMATCH", "tab changed");
        ((SelectionItemPattern)pattern).Select();
        return new JsonObject { ["how"] = "selectTab" };
    }

    public static Dictionary<string, object> ClickElement(string id, string button, int count)
    {
        var el = GetElement(id);
        string how;
        if (button == "left" && count == 1 && el.TryGetCurrentPattern(InvokePattern.Pattern, out object ip))
        {
            ((InvokePattern)ip).Invoke();
            how = "invoke";
        }
        else if (button == "left" && count == 1 && el.TryGetCurrentPattern(TogglePattern.Pattern, out object tp))
        {
            ((TogglePattern)tp).Toggle();
            how = "toggle";
        }
        else
        {
            (int cx, int cy) = ClickPoint(el);
            DesktopOps.ClickAt(cx, cy, button, count);
            how = "coordinate";
        }
        return new Dictionary<string, object>
        {
            ["element"] = id,
            ["how"] = how,
            ["name"] = Safe(() => el.Current.Name, ""),
            ["type"] = Safe(() => el.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""), "?"),
        };
    }

    public static (int x, int y) ClickPoint(AutomationElement el)
    {
        if (el.TryGetClickablePoint(out System.Windows.Point pt))
            return ((int)pt.X, (int)pt.Y);
        var r = Safe(() => el.Current.BoundingRectangle, System.Windows.Rect.Empty);
        if (r.IsEmpty || r.Width <= 0 || r.Height <= 0)
        {
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object sp))
            {
                ((SelectionItemPattern)sp).Select();
                throw new InvalidOperationException("element has no clickable area; selected it via SelectionItemPattern instead");
            }
            throw new InvalidOperationException("element has no clickable area (offscreen or zero-size)");
        }
        return ((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
    }

    public static Dictionary<string, object> SetValue(string id, string text)
    {
        var el = GetElement(id);
        if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object vp))
        {
            var v = (ValuePattern)vp;
            if (v.Current.IsReadOnly) throw new InvalidOperationException("element value is read-only");
            v.SetValue(text);
            return new Dictionary<string, object> { ["element"] = id, ["how"] = "value-pattern", ["value"] = text };
        }
        try { el.SetFocus(); } catch { /* some elements refuse focus */ }
        Thread.Sleep(80);
        DesktopOps.TypeText(text);
        return new Dictionary<string, object> { ["element"] = id, ["how"] = "focus+type", ["value"] = text };
    }

    public static Dictionary<string, object> ScrollIntoView(string id)
    {
        var el = GetElement(id);
        if (el.TryGetCurrentPattern(ScrollItemPattern.Pattern, out object sp))
        {
            ((ScrollItemPattern)sp).ScrollIntoView();
            return new Dictionary<string, object> { ["element"] = id, ["how"] = "scroll-item" };
        }
        throw new InvalidOperationException("element does not support ScrollItemPattern");
    }

    public static long CacheHwnd { get { lock (Gate) return _cacheHwnd; } }
}
