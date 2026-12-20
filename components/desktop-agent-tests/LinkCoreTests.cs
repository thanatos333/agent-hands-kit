namespace DesktopAgent;

/// <summary>LinkCore selection tests: the `links` action must hand a
/// first-time caller a clean list — unusable rows (no text, no URL) gone,
/// exact duplicates gone, the cap honoured, and every kept row pointing
/// back at the raw entry whose live element gets registered under the
/// new id. No desktop, no UIA.</summary>
internal static class LinkCoreTests
{
    private static LinkCore.Raw R(string text, string href) => new(text, href, null, false, false);

    internal static void Run(Action<string, bool> check)
    {
        // --- unusable rows are dropped, usable neighbours survive
        {
            var sel = LinkCore.Select(new[] { R("", ""), R("  ", " "), R("Post A", "https://x/1"), R("", "https://x/2") }, 200, null);
            check("links unusable dropped (empty text AND href)", sel.Links.Count == 2 && sel.Unusable == 2);
            check("links href-only row kept", sel.Links.Any(k => k.Link.Href == "https://x/2"));
        }

        // --- duplicates: same text + same href collapses to the first occurrence
        {
            var raw = new[] { R("comments", "https://x/1"), R("other", "https://x/2"), R("comments", "https://x/1") };
            var sel = LinkCore.Select(raw, 200, null);
            check("links exact duplicate removed", sel.Links.Count == 2 && sel.Duplicates == 1);
            check("links duplicate keeps first raw index", sel.Links[0].Index == 0 && sel.Links[1].Index == 1);
        }

        // --- same href with different text, and same text with different href, are NOT duplicates
        {
            var sel = LinkCore.Select(new[] { R("a", "https://x/1"), R("b", "https://x/1"), R("a", "https://x/2") }, 200, null);
            check("links same-href-different-text kept", sel.Links.Count == 3 && sel.Duplicates == 0);
        }

        // --- whitespace is normalised before the duplicate check
        {
            var sel = LinkCore.Select(new[] { R(" post ", "https://x/1"), R("post", " https://x/1 ") }, 200, null);
            check("links duplicate after trim", sel.Links.Count == 1 && sel.Duplicates == 1);
        }

        // --- the cap keeps the first rows in document order and flags truncation
        {
            var raw = Enumerable.Range(1, 5).Select(i => R($"post {i}", $"https://x/{i}")).ToArray();
            var sel = LinkCore.Select(raw, 2, null);
            check("links cap keeps first rows", sel.Links.Count == 2 && sel.Links[0].Index == 0 && sel.Links[1].Index == 1 && sel.Truncated);
            var exact = LinkCore.Select(raw, 5, null);
            check("links exactly at cap is not truncated", exact.Links.Count == 5 && !exact.Truncated);
        }

        // --- max is clamped into [1, HardMax]; 0 and negatives mean the default
        {
            var raw = Enumerable.Range(1, 3).Select(i => R($"p{i}", $"https://x/{i}")).ToArray();
            check("links max 0 falls back to default", LinkCore.Select(raw, 0, null).Links.Count == 3);
            check("links negative max falls back to default", LinkCore.Select(raw, -5, null).Links.Count == 3);
            var big = Enumerable.Range(1, LinkCore.HardMax + 10).Select(i => R($"p{i}", $"https://x/{i}")).ToArray();
            var sel = LinkCore.Select(big, LinkCore.HardMax + 500, null);
            check("links max clamped to HardMax", sel.Links.Count == LinkCore.HardMax && sel.Truncated);
        }

        // --- the filter matches text or href, case-insensitively, before dedup/cap accounting
        {
            var raw = new[] { R("Rust release", "https://x/1"), R("other", "https://x/RUST"), R("nothing", "https://x/3") };
            var sel = LinkCore.Select(raw, 200, "rust");
            check("links filter matches text and href ignoring case", sel.Links.Count == 2 && sel.Filtered == 1);
            check("links blank filter is no filter", LinkCore.Select(raw, 200, "  ").Links.Count == 3);
            check("links filter matching nothing keeps none", LinkCore.Select(raw, 200, "zzz").Links.Count == 0);
        }

        // --- kept indices always point at the raw row that carries the element
        {
            var raw = new[] { R("", ""), R("dup", "https://x/1"), R("dup", "https://x/1"), R("last", "https://x/9") };
            var sel = LinkCore.Select(raw, 200, null);
            check("links kept indices map to first occurrences",
                sel.Links.Count == 2 && sel.Links[0].Index == 1 && sel.Links[1].Index == 3);
            check("links raw count reported", sel.RawCount == 4);
        }

        // --- rect / flags pass through untouched (the response renders them)
        {
            var raw = new[] { new LinkCore.Raw("a", "https://x/1", new[] { 1, 2, 30, 13 }, true, true) };
            var sel = LinkCore.Select(raw, 200, null);
            var link = sel.Links[0].Link;
            check("links rect and flags pass through",
                link.Rect!.SequenceEqual(new[] { 1, 2, 30, 13 }) && link.Offscreen && link.Disabled);
        }
    }
}
