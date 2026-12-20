using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;

namespace DesktopAgent;

/// <summary>The `links` action: one call that walks a window's UIA tree
/// as deep as the hyperlinks inside it sit (page links live far below the
/// depth a normal snapshot uses — on a forum listing they are at depth
/// 12-14 while snapshot defaults to 10) and returns them with their URLs
/// and element ids (l1, l2, ...) that `click` accepts. The click runs the
/// element itself (Invoke), so opening an item in a dense list of links
/// needs no screenshot coordinates at all: measured against coordinate
/// clicks on a live forum listing, the identifier route landed 10/10 at
/// an 8 s median where coordinates landed 4/10 at 27 s (2026-12-20
/// trial). Depth and scan limits are server-side defaults on purpose —
/// a first-time caller has nothing to tune. With storeRefs, the kept
/// links additionally enter the Phase 2 ref store under durable names
/// and the reply omits their URLs (the server holds them), so a later
/// open-ref / verify can use them without the model ever transcribing
/// a URL or id.</summary>
internal static class LinkOps
{
    private const int MaxDepth = 40;
    private const int RawCap = 20000;

    public static JsonObject Links(IntPtr hwnd, int max, string? contains, bool storeRefs = false, int ttlMs = 0)
    {
        var rootEl = AutomationElement.FromHandle(hwnd)
            ?? throw new InvalidOperationException("UI Automation could not attach to the window");

        // Cache the handful of properties the walk reads (same technique
        // as the delta snapshot): one navigation call per element, and the
        // elements stay usable for Current-pattern calls afterwards.
        var cache = new CacheRequest { TreeScope = TreeScope.Element };
        foreach (var p in new[]
        {
            AutomationElement.ControlTypeProperty, AutomationElement.NameProperty,
            AutomationElement.BoundingRectangleProperty, AutomationElement.IsOffscreenProperty,
            AutomationElement.IsEnabledProperty,
        })
            cache.Add(p);
        using var activation = cache.Activate();

        var raw = new List<LinkCore.Raw>();
        var elements = new List<AutomationElement>();
        string document = "";
        int visited = 0;
        bool walkTruncated = false;

        void Walk(AutomationElement el, int depth)
        {
            if (visited >= RawCap) { walkTruncated = true; return; }
            visited++;
            ControlType? type = null;
            try { type = el.Cached.ControlType; } catch { /* element died mid-walk */ }
            if (type == ControlType.Hyperlink)
            {
                string name = "", href = "";
                int[]? rect = null;
                bool off = false, enabled = true;
                try { name = el.Cached.Name ?? ""; } catch { }
                try
                {
                    var r = el.Cached.BoundingRectangle;
                    if (!r.IsEmpty && r.Width > 0 && r.Height > 0)
                        rect = new[] { (int)r.X, (int)r.Y, (int)r.Width, (int)r.Height };
                }
                catch { }
                try { off = el.Cached.IsOffscreen; } catch { }
                try { enabled = el.Cached.IsEnabled; } catch { }
                // The URL is read live, not from the cache: a cached
                // ValuePattern does not surface its Value (the plain
                // snapshot reads Current the same way).
                try
                {
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
                        href = ((ValuePattern)vp).Current.Value ?? "";
                }
                catch { }
                raw.Add(new LinkCore.Raw(name.Trim(), href.Trim(), rect, off, !enabled));
                elements.Add(el);
            }
            else if (type == ControlType.Document && document.Length == 0)
            {
                try { document = el.Cached.Name ?? ""; } catch { }
            }
            if (depth >= MaxDepth) return;
            var walker = TreeWalker.ControlViewWalker;
            AutomationElement? child = null;
            try { child = walker.GetFirstChild(el, cache); } catch { }
            while (child != null)
            {
                Walk(child, depth + 1);
                if (visited >= RawCap) { walkTruncated = true; return; }
                AutomationElement? next = null;
                try { next = walker.GetNextSibling(child, cache); } catch { }
                child = next;
            }
        }
        Walk(rootEl, 0);

        var sel = LinkCore.Select(raw, max, contains);
        var ids = UiaOps.RegisterLinks(sel.Links.Select(k => elements[k.Index]).ToList());
        string winName = "";
        try { winName = rootEl.Current.Name ?? ""; } catch { }
        // storeRefs (Phase 2): the kept links also enter the ref store
        // under durable names, and the reply then omits the URLs — the
        // server holds them, so they are never transcribed by the model.
        List<string>? refNames = null;
        if (storeRefs)
            refNames = RefOps.StoreLinks(hwnd.ToInt64(), winName,
                sel.Links.Select(k => (k.Link.Text.Trim(), k.Link.Href.Trim())).ToList(), ttlMs);
        var arr = new JsonArray();
        for (int i = 0; i < sel.Links.Count; i++)
        {
            var link = sel.Links[i].Link;
            var o = new JsonObject
            {
                ["id"] = ids[i],
                ["text"] = link.Text.Trim(),
            };
            if (refNames != null) o["ref"] = refNames[i];
            else o["href"] = link.Href.Trim();
            if (link.Rect != null) o["r"] = JsonNode.Parse(JsonSerializer.Serialize(link.Rect));
            if (link.Offscreen) o["off"] = 1;
            if (link.Disabled) o["en"] = 0;
            arr.Add(o);
        }
        var data = new JsonObject
        {
            ["window"] = new JsonObject { ["hwnd"] = hwnd.ToInt64(), ["name"] = winName },
            ["links"] = arr,
            ["count"] = sel.Links.Count,
            ["rawLinks"] = sel.RawCount,
            ["duplicatesRemoved"] = sel.Duplicates,
            ["truncated"] = sel.Truncated || walkTruncated,
            ["legend"] = refNames != null
                ? "id, text, ref, r=[x,y,w,h], off=1 if offscreen, en=0 if disabled"
                : "id, text, href, r=[x,y,w,h], off=1 if offscreen, en=0 if disabled",
            ["note"] = refNames != null
                ? "Each link is also stored server-side under its ref: open one later with open-ref <ref> — the server re-resolves the element by its stored URL in this window and Invokes it, so refs survive later links/snapshot calls and list re-renders (the l-ids above are refreshed by each links call and do not). Verify the landing with verify: document-name, plus document-url with the same ref. A ref whose target vanished or became ambiguous fails with a REF_* error instead of opening something else."
                : "Open one with click <id>: the click runs the element itself (Invoke) — no coordinates, so rows shifting cannot make it miss. Verify the landing with snapshot: the new page's Document name and the item's own id must both match (an id alone can also appear inside other items' pages). Ids are refreshed by each links call.",
        };
        if (refNames != null)
        {
            data["refsStored"] = refNames.Count;
            if (refNames.Count > 0) { data["refsFirst"] = refNames[0]; data["refsLast"] = refNames[^1]; }
        }
        if (document.Length > 0) data["document"] = document;
        if (sel.Unusable > 0) data["unusableDropped"] = sel.Unusable;
        if (sel.Filtered > 0) data["filteredOut"] = sel.Filtered;
        return data;
    }
}
