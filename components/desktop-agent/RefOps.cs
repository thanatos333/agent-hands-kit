using System.Text.Json.Nodes;
using System.Windows.Automation;

namespace DesktopAgent;

/// <summary>The server side of `ref` (Phase 2, proposal 2): the store
/// itself, the ref-put / ref-list / ref-get actions, paste-by-ref,
/// verify check refs, and open-ref — re-resolving a stored link in its
/// window by URL (never by position or by a stale element handle) and
/// invoking it. Refs live in memory only: they die with the server,
/// carry a TTL, and a name is never reused, so a stale ref can only
/// fail loudly (REF_*), never land on a different target.</summary>
internal static class RefOps
{
    internal static readonly RefCore.Store Store = new(() => DateTime.UtcNow);

    private const int MaxDepth = 40;
    private const int RawCap = 20000;

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ------------------------------------------------------------- store
    /// <summary>Called by LinkOps when a links call asks for refs: every
    /// kept link is stored under a fresh name, in the same order.</summary>
    public static List<string> StoreLinks(long hwnd, string windowTitle,
        IReadOnlyList<(string Text, string Href)> links, int ttlMs)
    {
        int ttl = ttlMs == 0 ? RefCore.DefaultTtlMs : ttlMs;
        var now = Store.Now();
        var names = new List<string>(links.Count);
        foreach (var (text, href) in links)
        {
            string name = Store.AllocateName();
            Store.Add(new RefCore.Entry(name, RefCore.Kind.Link, text, href, null, "link",
                RefCore.ExtractTargetId(href), hwnd, windowTitle, now, now.AddMilliseconds(ttl)));
            names.Add(name);
        }
        return names;
    }

    /// <summary>Resolve a name to an active entry, or throw the REF_*
    /// error that says exactly why it cannot be used.</summary>
    public static RefCore.Entry ResolveActive(string name)
    {
        var (e, state) = Store.Lookup(name);
        if (state == RefCore.State.Unknown)
            throw new AgentError("REF_UNKNOWN",
                $"no ref named '{name}' in this server session (refs are memory-only: they die with the server and names are never reused)",
                "store it again: links --refs for a page link, ref-put for a value");
        if (state == RefCore.State.Expired)
            throw new AgentError("REF_EXPIRED",
                $"ref '{name}' expired at {e!.ExpiresUtc:yyyy-MM-ddTHH:mm:ss}Z and is never silently re-bound to another target",
                "store it again: links --refs for a page link, ref-put for a value");
        return e!;
    }

    // ------------------------------------------------------------- actions
    public static JsonObject Put(JsonObject req)
    {
        var (p, err) = RefCore.ParsePut(req);
        if (err != null) throw new AgentError("BAD_ARGUMENT", err, "capabilities --command ref-put");
        var now = Store.Now();
        string name = p!.Name ?? Store.AllocateName();
        var entry = new RefCore.Entry(name, RefCore.Kind.Value, p.Label, null, p.Value,
            p.SubKind, null, 0, "", now, now.AddMilliseconds(p.TtlMs));
        try { Store.Add(entry); }
        catch (InvalidOperationException ex)
        {
            throw new AgentError("BAD_ARGUMENT", ex.Message, "choose a different name, or omit it for an automatic one");
        }
        return new JsonObject
        {
            ["ref"] = name,
            ["kind"] = "value",
            ["subKind"] = p.SubKind,
            ["chars"] = p.Value.Length,
            ["expiresAt"] = entry.ExpiresUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["note"] = "Use it without re-typing the value: paste --ref, a verify check with \"ref\" (body/value/path), or ref-get to read it back.",
        };
    }

    public static JsonObject List(JsonObject req)
    {
        bool includeExpired = req["includeExpired"] is JsonValue iv && iv.TryGetValue<bool>(out var b) && b;
        var now = Store.Now();
        var arr = new JsonArray();
        foreach (var e in Store.All())
        {
            var (_, state) = Store.Lookup(e.Name);
            if (state == RefCore.State.Expired && !includeExpired) continue;
            var o = new JsonObject
            {
                ["ref"] = e.Name,
                ["kind"] = e.Kind == RefCore.Kind.Link ? "link" : "value",
                ["label"] = Trunc(e.Label, 80),
                ["state"] = state == RefCore.State.Active ? "active" : "expired",
                ["expiresInSec"] = (int)(e.ExpiresUtc - now).TotalSeconds,
            };
            if (e.TargetId != null) o["targetId"] = e.TargetId;
            if (e.Kind == RefCore.Kind.Value) { o["subKind"] = e.SubKind; o["chars"] = e.Value!.Length; }
            if (e.Kind == RefCore.Kind.Link && e.WindowTitle.Length > 0) o["window"] = Trunc(e.WindowTitle, 60);
            arr.Add(o);
        }
        return new JsonObject
        {
            ["refs"] = arr,
            ["count"] = arr.Count,
            ["note"] = "Payloads (URLs, stored text) are not listed; ref-get reads one back, open-ref follows a link ref.",
        };
    }

    public static JsonObject Get(JsonObject req)
    {
        var (name, err) = RefCore.ParseRefName(req);
        if (err != null) throw new AgentError("BAD_ARGUMENT", err, "capabilities --command ref-get");
        var e = ResolveActive(name!);
        var o = new JsonObject
        {
            ["ref"] = e.Name,
            ["kind"] = e.Kind == RefCore.Kind.Link ? "link" : "value",
            ["label"] = e.Label,
        };
        if (e.Kind == RefCore.Kind.Link)
        {
            o["href"] = e.Href;
            if (e.TargetId != null) o["targetId"] = e.TargetId;
            if (e.WindowTitle.Length > 0) o["window"] = e.WindowTitle;
        }
        else
        {
            o["value"] = e.Value;
            o["subKind"] = e.SubKind;
        }
        return o;
    }

    /// <summary>The text a paste should enter for a ref: a value ref's
    /// stored string, or a link ref's URL.</summary>
    public static string ResolveText(string name)
    {
        var e = ResolveActive(name);
        return e.Kind == RefCore.Kind.Link ? e.Href! : e.Value!;
    }

    // ------------------------------------------------------------- verify integration
    /// <summary>Resolve "ref" inside verify checks before VerifyCore
    /// sees the request: the ref key is replaced by the concrete field
    /// the kind compares against, filled from the stored entry — so the
    /// model confirms a landing or a body without ever re-typing the
    /// URL, id or text. A check carrying both ref and its target field
    /// is refused as ambiguous.</summary>
    public static void ResolveCheckRefs(JsonObject req)
    {
        if (req["checks"] is not JsonArray checks) return; // VerifyCore.Parse reports it
        foreach (var node in checks)
        {
            if (node is not JsonObject c || !c.ContainsKey("ref")) continue;
            if (c["ref"] is not JsonValue rv || !rv.TryGetValue<string>(out var name) || name.Length == 0)
                throw new AgentError("BAD_ARGUMENT", "a check's 'ref' must be a non-empty string", "capabilities --command verify");
            var e = ResolveActive(name);
            string kind = c["kind"] is JsonValue kv && kv.TryGetValue<string>(out var k) ? k : "";
            string field, value;
            switch (kind)
            {
                case "document-url":
                    if (e.Kind != RefCore.Kind.Link) throw KindError(name, kind, "a link ref");
                    field = "pathId"; value = e.TargetId ?? e.Href!;
                    break;
                case "link-target":
                    if (e.Kind != RefCore.Kind.Link) throw KindError(name, kind, "a link ref");
                    field = "hrefEquals"; value = e.Href!;
                    break;
                case "element-value":
                    if (e.Kind != RefCore.Kind.Value) throw KindError(name, kind, "a value ref");
                    field = "equals"; value = e.Value!;
                    break;
                case "related-elements":
                    if (e.Kind != RefCore.Kind.Value) throw KindError(name, kind, "a value ref");
                    field = "bodyEquals"; value = e.Value!;
                    break;
                case "file-result":
                    if (e.Kind != RefCore.Kind.Value) throw KindError(name, kind, "a value ref");
                    field = "path"; value = e.Value!;
                    break;
                default:
                    throw new AgentError("BAD_ARGUMENT",
                        $"verify kind '{kind}' does not accept a ref",
                        "refs work with document-url / link-target (link refs) and element-value / related-elements / file-result (value refs)");
            }
            if (c.ContainsKey(field))
                throw new AgentError("BAD_ARGUMENT",
                    $"check '{(c["id"] is JsonValue idv && idv.TryGetValue<string>(out var id) ? id : "?")}' has both 'ref' and '{field}'; use one",
                    "drop the explicit field and let the ref supply it, or drop the ref");
            c.Remove("ref");
            c[field] = value;
        }
    }

    private static AgentError KindError(string name, string kind, string wants) =>
        new("REF_KIND", $"ref '{name}' cannot serve a {kind} check (it is not {wants})",
            "store the right kind of ref: links --refs for links, ref-put for values");

    // ------------------------------------------------------------- open-ref
    public static JsonObject Open(JsonObject req)
    {
        var (name, err) = RefCore.ParseRefName(req);
        if (err != null) throw new AgentError("BAD_ARGUMENT", err, "capabilities --command open-ref");
        var e = ResolveActive(name!);
        if (e.Kind != RefCore.Kind.Link)
            throw new AgentError("REF_KIND",
                $"ref '{name}' holds a stored value, not a link; nothing was opened",
                "ref-get reads it back; paste --ref enters it");

        AutomationElement root;
        try
        {
            root = AutomationElement.FromHandle(new IntPtr(e.WindowHwnd))
                ?? throw new InvalidOperationException("no element");
            _ = root.Current.Name;
        }
        catch
        {
            throw new AgentError("REF_WINDOW_GONE",
                $"the window ref '{name}' was captured from no longer exists; nothing was clicked",
                "re-run links --refs in the current window");
        }

        var (pairs, elements) = WalkLinks(root);
        var (idx, selErr) = RefCore.SelectMatch(pairs, e.Href!, e.Label);
        if (selErr == "gone")
            throw new AgentError("REF_TARGET_GONE",
                $"no element in the window still points at ref '{name}'s URL (the list changed); nothing was clicked",
                "re-run links --refs and pick the target again");
        if (selErr == "ambiguous")
            throw new AgentError("REF_AMBIGUOUS",
                $"several elements match ref '{name}'s URL and text; refusing to guess, nothing was clicked",
                "re-run links and click the element id directly");

        string how = InvokeElement(elements[idx]);
        var o = new JsonObject
        {
            ["ref"] = name,
            ["kind"] = "link",
            ["text"] = Trunc(e.Label, 80),
            ["how"] = how,
        };
        if (e.TargetId != null) o["targetId"] = e.TargetId;
        return o;
    }

    /// <summary>The LinkOps walk, kept local: hyperlinks only, with the
    /// live elements beside their (href, text) pairs in document order.
    /// href is read Current (a cached ValuePattern does not surface
    /// its Value), exactly as in links.</summary>
    private static (List<(string Href, string Text)>, List<AutomationElement>) WalkLinks(AutomationElement rootEl)
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element };
        foreach (var p in new[]
        {
            AutomationElement.ControlTypeProperty, AutomationElement.NameProperty,
            AutomationElement.BoundingRectangleProperty, AutomationElement.IsOffscreenProperty,
            AutomationElement.IsEnabledProperty,
        })
            cache.Add(p);
        using var activation = cache.Activate();

        var pairs = new List<(string, string)>();
        var elements = new List<AutomationElement>();
        int visited = 0;

        void Walk(AutomationElement el, int depth)
        {
            if (visited >= RawCap) return;
            visited++;
            ControlType? type = null;
            try { type = el.Cached.ControlType; } catch { /* element died mid-walk */ }
            if (type == ControlType.Hyperlink)
            {
                string name = "", href = "";
                try { name = el.Cached.Name ?? ""; } catch { }
                try
                {
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
                        href = ((ValuePattern)vp).Current.Value ?? "";
                }
                catch { }
                pairs.Add((href.Trim(), name.Trim()));
                elements.Add(el);
            }
            if (depth >= MaxDepth) return;
            var walker = TreeWalker.ControlViewWalker;
            AutomationElement? child = null;
            try { child = walker.GetFirstChild(el, cache); } catch { }
            while (child != null)
            {
                Walk(child, depth + 1);
                if (visited >= RawCap) return;
                AutomationElement? next = null;
                try { next = walker.GetNextSibling(child, cache); } catch { }
                child = next;
            }
        }
        Walk(rootEl, 0);
        return (pairs, elements);
    }

    /// <summary>Invoke the element itself where a pattern allows it
    /// (the UiaOps.ClickElement order: Invoke, Toggle, coordinate).</summary>
    private static string InvokeElement(AutomationElement el)
    {
        if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var ip))
        {
            ((InvokePattern)ip).Invoke();
            return "invoke";
        }
        if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
        {
            ((TogglePattern)tp).Toggle();
            return "toggle";
        }
        var (cx, cy) = UiaOps.ClickPoint(el);
        DesktopOps.ClickAt(cx, cy, "left", 1);
        return "coordinate";
    }
}
