namespace DesktopAgent;

/// <summary>Selection logic for the `links` action (the UIA walk lives in
/// LinkOps): from the raw hyperlinks found in a window, drop the ones a
/// caller cannot use (no text and no URL), drop exact duplicates, apply
/// the optional substring filter and the result cap. Pure and offline, so
/// the walker only has to feed Raw rows in document order; a kept row
/// carries its raw index so the caller can register the matching live
/// element under the new id.</summary>
internal static class LinkCore
{
    public const int DefaultMax = 200;
    public const int HardMax = 1000;

    /// <summary>One hyperlink as the walker found it. Rect is [x,y,w,h] in
    /// screen pixels, or null when the element reports no rectangle.</summary>
    public sealed record Raw(string Text, string Href, int[]? Rect, bool Offscreen, bool Disabled);

    /// <summary>A kept link; Index is its position in the raw list.</summary>
    public sealed record Kept(int Index, Raw Link);

    public sealed record Selection(List<Kept> Links, int RawCount, int Duplicates, int Unusable, int Filtered, bool Truncated);

    public static Selection Select(IReadOnlyList<Raw> raw, int max, string? contains)
    {
        if (max < 1) max = DefaultMax;
        if (max > HardMax) max = HardMax;
        string? filter = string.IsNullOrWhiteSpace(contains) ? null : contains.Trim();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<Kept>();
        int duplicates = 0, unusable = 0, filtered = 0;
        for (int i = 0; i < raw.Count; i++)
        {
            var r = raw[i];
            string text = (r.Text ?? "").Trim();
            string href = (r.Href ?? "").Trim();
            if (text.Length == 0 && href.Length == 0) { unusable++; continue; }
            if (filter != null &&
                !text.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !href.Contains(filter, StringComparison.OrdinalIgnoreCase)) { filtered++; continue; }
            if (!seen.Add(href + "\n" + text)) { duplicates++; continue; }
            kept.Add(new Kept(i, r));
        }
        bool truncated = kept.Count > max;
        if (truncated) kept.RemoveRange(max, kept.Count - max);
        return new Selection(kept, raw.Count, duplicates, unusable, filtered, truncated);
    }
}
