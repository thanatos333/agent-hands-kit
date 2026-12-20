using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DesktopAgent;

/// <summary>Phase 2, proposal 2 ("ref"): the pure logic of durable
/// server-side references. Long identifiers (URLs, post ids, file paths,
/// draft bodies) are held by the server under short names (r1, r2, ...)
/// so the model never has to read them out of one response and re-type
/// them into the next request — the transcription step where ids get
/// mistyped (a real incident: a Reddit post id copied with two letters
/// swapped, 2026-12-20). A ref records what it points at, where it was
/// captured and when it expires; an expired or unresolvable ref is an
/// error, never a guess, and a name is never re-bound to another target.
/// The UIA side (storing links, re-resolving and invoking an element)
/// lives in RefOps; everything here is offline and unit-tested.</summary>
internal static class RefCore
{
    public const int DefaultTtlMs = 30 * 60 * 1000;
    public const int MinTtlMs = 1000;
    public const int MaxTtlMs = 24 * 60 * 60 * 1000;
    public const int MaxValueChars = 200_000;
    public const int MaxLabelChars = 200;

    public enum Kind { Link, Value }
    public enum State { Active, Expired, Unknown }

    /// <summary>One stored reference. Link refs carry Href + the window
    /// they were captured from; value refs carry the stored string and a
    /// SubKind ("value" | "url" | "file"). TargetId is the short public
    /// identifier extracted from a link's URL (e.g. a post id), safe to
    /// show the model for choosing and for verify pathId checks.</summary>
    public sealed record Entry(string Name, Kind Kind, string Label, string? Href, string? Value,
        string SubKind, string? TargetId, long WindowHwnd, string WindowTitle,
        DateTime CreatedUtc, DateTime ExpiresUtc);

    /// <summary>The in-memory store. Names from AllocateName are
    /// monotonic (r1, r2, ...) and never reused within the process, so a
    /// stale name can only ever be expired or unknown — never silently
    /// point at a different target. Caller-chosen names are validated
    /// and stay taken forever (even after expiry) for the same reason.
    /// The clock is injected so tests control expiry.</summary>
    public sealed class Store
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly Func<DateTime> _clock;
        private int _counter;

        public Store(Func<DateTime> clock) => _clock = clock;

        public DateTime Now() => _clock();

        public string AllocateName()
        {
            lock (_gate) return "r" + (++_counter);
        }

        public void Add(Entry e)
        {
            lock (_gate)
            {
                if (_entries.ContainsKey(e.Name))
                    throw new InvalidOperationException($"ref name '{e.Name}' is already in use");
                _entries[e.Name] = e;
            }
        }

        public (Entry?, State) Lookup(string name)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(name, out var e)) return (null, State.Unknown);
                return (e, _clock() >= e.ExpiresUtc ? State.Expired : State.Active);
            }
        }

        public List<Entry> All()
        {
            lock (_gate)
                return _entries.Values.OrderBy(e => e.CreatedUtc).ThenBy(e => e.Name, StringComparer.Ordinal).ToList();
        }

        public int Count { get { lock (_gate) return _entries.Count; } }
    }

    private static readonly Regex NameShape = new("^[a-z][a-z0-9-]{0,31}$", RegexOptions.Compiled);
    private static readonly Regex ReservedShape = new("^[levd][0-9]+$", RegexOptions.Compiled);

    /// <summary>Caller-chosen names must be short, lowercase and must
    /// not collide with the element-id (e/l), evidence-id (v) or delta
    /// (d) shapes, so a ref can never be mistaken for one of those.</summary>
    public static string? ValidateName(string name)
    {
        if (name.Length == 0) return "ref name must not be empty";
        if (!NameShape.IsMatch(name)) return $"ref name '{name}' must match [a-z][a-z0-9-]{{0,31}}";
        if (ReservedShape.IsMatch(name)) return $"ref name '{name}' collides with the element/evidence id shapes; pick another";
        return null;
    }

    public static int ResolveTtlMs(int requested, out string? error)
    {
        error = null;
        if (requested == 0) return DefaultTtlMs;
        if (requested < MinTtlMs || requested > MaxTtlMs)
        {
            error = $"ttlMs must be 0 (default {DefaultTtlMs}) or between {MinTtlMs} and {MaxTtlMs}";
            return 0;
        }
        return requested;
    }

    /// <summary>The short public identifier inside a URL: a
    /// /comments/&lt;id&gt; path segment (Reddit-style) or an id= query
    /// parameter. Anything else yields null — the full URL then stays
    /// the identity and is never shown to the model.</summary>
    public static string? ExtractTargetId(string? href)
    {
        if (string.IsNullOrEmpty(href)) return null;
        var m = Regex.Match(href, "/comments/([A-Za-z0-9]{4,16})(?:[/?#]|$)");
        if (m.Success) return m.Groups[1].Value;
        m = Regex.Match(href, "[?&]id=([A-Za-z0-9_-]{4,32})(?:[&#]|$)");
        if (m.Success) return m.Groups[1].Value;
        return null;
    }

    /// <summary>Re-resolution of a stored link against a fresh walk of
    /// its window: candidates are (href, text) pairs in document order.
    /// Exactly one href match wins outright (link text legitimately
    /// changes under a stable URL — a comment count ticking up must not
    /// lose the target). Several href matches are narrowed by the
    /// stored text; if that does not leave exactly one, the ref is
    /// ambiguous and the caller must refuse rather than guess.</summary>
    public static (int Index, string? Error) SelectMatch(
        IReadOnlyList<(string Href, string Text)> candidates, string href, string text)
    {
        var byHref = new List<int>();
        for (int i = 0; i < candidates.Count; i++)
            if (string.Equals(candidates[i].Href, href, StringComparison.Ordinal)) byHref.Add(i);
        if (byHref.Count == 0) return (-1, "gone");
        if (byHref.Count == 1) return (byHref[0], null);
        int found = -1, n = 0;
        foreach (int i in byHref)
            if (string.Equals(candidates[i].Text, text, StringComparison.Ordinal)) { found = i; n++; }
        return n == 1 ? (found, null) : (-1, "ambiguous");
    }

    public sealed record PutRequest(string Value, string? Name, string Label, string SubKind, int TtlMs);

    /// <summary>Parse a ref-put request. The value is the payload the
    /// server will hold; label/kind are metadata only.</summary>
    public static (PutRequest?, string?) ParsePut(JsonObject req)
    {
        if (req["value"] is not JsonValue vv || !vv.TryGetValue<string>(out var value))
            return (null, "ref-put needs a 'value' string");
        if (value.Length == 0) return (null, "ref-put 'value' must not be empty");
        if (value.Length > MaxValueChars) return (null, $"ref-put 'value' is {value.Length} chars; the limit is {MaxValueChars}");
        string? name = null;
        if (req["name"] != null)
        {
            if (req["name"] is not JsonValue nv || !nv.TryGetValue<string>(out var nameVal))
                return (null, "ref-put 'name' must be a string");
            name = nameVal;
            if (ValidateName(name) is string ne) return (null, ne);
        }
        string label = "";
        if (req["label"] != null)
        {
            if (req["label"] is not JsonValue lv || !lv.TryGetValue<string>(out var labelVal))
                return (null, "ref-put 'label' must be a string");
            label = labelVal;
            if (label.Length > MaxLabelChars) return (null, $"ref-put 'label' is limited to {MaxLabelChars} chars");
        }
        string subKind = "value";
        if (req["kind"] != null)
        {
            if (req["kind"] is not JsonValue kv || !kv.TryGetValue<string>(out var subKindVal))
                return (null, "ref-put 'kind' must be a string");
            subKind = subKindVal;
            if (subKind is not ("value" or "url" or "file"))
                return (null, "ref-put 'kind' must be 'value', 'url' or 'file'");
        }
        int ttlReq = 0;
        if (req["ttlMs"] != null)
        {
            if (req["ttlMs"] is not JsonValue tv || !tv.TryGetValue<int>(out ttlReq))
                return (null, "ref-put 'ttlMs' must be an integer");
        }
        int ttl = ResolveTtlMs(ttlReq, out var terr);
        if (terr != null) return (null, terr);
        return (new PutRequest(value, name, label, subKind, ttl), null);
    }

    /// <summary>The shared 'ref' field of open-ref / ref-get.</summary>
    public static (string?, string?) ParseRefName(JsonObject req)
    {
        if (req["ref"] is not JsonValue rv || !rv.TryGetValue<string>(out var name) || name.Length == 0)
            return (null, "a non-empty 'ref' string is required");
        return (name, null);
    }
}
