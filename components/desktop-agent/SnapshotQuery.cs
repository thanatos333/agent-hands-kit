using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DesktopAgent;

/// <summary>Speed-adopt item 3 (query-narrowed snapshot + skip-if-unchanged polling).
/// Pure logic only, so it is unit tested offline: parsing the query, matching
/// one snapshot record, hashing the records a response would carry, and the
/// per-scope "last hash" memory that turns a repeated poll into a tiny
/// "unchanged" answer. Clean implementation of the idea in Orbiter's
/// ui_map(query) / skip_if_unchanged (MIT); no code was taken from it.</summary>
internal static class SnapshotQuery
{
    /// <summary>Terms: every term must occur (case-insensitive) in the element's
    /// name, automation id or value. Roles: control type names (e.g. Button);
    /// empty means any type. Limit: most matches returned.</summary>
    internal sealed record Spec(string[] Terms, string[] Roles, int Limit);

    /// <summary>status features: query/role/limit + skipIfUnchanged/ifHash (item 3),
    /// and the delta change list v2 + mirror (item 2).</summary>
    internal const string FeatureId = "snapshot.query.v1";
    internal const string ChangesFeatureId = "snapshot.changes.v2";

    internal const int DefaultLimit = 20;
    internal const int MaxLimit = 300;

    /// <summary>Null when neither a query nor a role was given (a normal snapshot).
    /// Throws ArgumentException on bad input (blank query, too long, bad limit).</summary>
    internal static Spec? Parse(string? query, string? role, int? limit)
    {
        if (query == null && role == null)
        {
            if (limit != null) throw new ArgumentException("limit requires query or role");
            return null;
        }
        string[] terms = [];
        if (query != null)
        {
            if (query.Length > 200) throw new ArgumentException("query must be at most 200 characters");
            terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (terms.Length == 0) throw new ArgumentException("query must contain a non-blank term");
        }
        string[] roles = [];
        if (role != null)
        {
            roles = role.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (roles.Length == 0) throw new ArgumentException("role must name a control type, e.g. Button or Button,MenuItem");
        }
        int lim = limit ?? DefaultLimit;
        if (lim < 1 || lim > MaxLimit) throw new ArgumentException($"limit must be 1..{MaxLimit}");
        return new Spec(terms, roles, lim);
    }

    private static string Str(IReadOnlyDictionary<string, object> rec, string key) =>
        rec.TryGetValue(key, out var v) && v != null ? v.ToString() ?? "" : "";

    internal static bool Matches(Spec spec, IReadOnlyDictionary<string, object> rec)
    {
        if (spec.Roles.Length > 0)
        {
            string t = Str(rec, "t");
            if (!spec.Roles.Any(r => string.Equals(r, t, StringComparison.OrdinalIgnoreCase))) return false;
        }
        if (spec.Terms.Length == 0) return true;
        string hay = Str(rec, "n") + "\u0001" + Str(rec, "aid") + "\u0001" + Str(rec, "val");
        foreach (var term in spec.Terms)
            if (hay.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    /// <summary>The compact form of a match: drop parent/depth links (a
    /// narrowed result is a flat list) but keep the id, which stays clickable.</summary>
    internal static Dictionary<string, object> Compact(IReadOnlyDictionary<string, object> rec)
    {
        var d = new Dictionary<string, object>(rec.Count);
        foreach (var (k, v) in rec)
            if (k is not ("p" or "d")) d[k] = v;
        return d;
    }

    /// <summary>Stable short hash (16 hex chars of SHA-256) of the records, in order.
    /// Equal hashes mean the caller would receive byte-identical element lists.</summary>
    internal static string Hash(IEnumerable<IReadOnlyDictionary<string, object>> records, string extra = "")
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(extra));
        foreach (var rec in records)
        {
            sha.AppendData(JsonSerializer.SerializeToUtf8Bytes(rec));
            sha.AppendData([0x1e]);
        }
        return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
    }
}

/// <summary>Remembers the last answer hash per scope (window + parameters) so a
/// repeated poll can be answered with "unchanged". A client hash, when given,
/// wins over the server's memory, so several clients polling the same window
/// do not confuse each other. Bounded: the oldest scopes are forgotten.</summary>
internal sealed class UnchangedTracker(int capacity = 64)
{
    private readonly Dictionary<string, (string Hash, long Seq)> _last = new();
    private long _seq;
    private readonly object _gate = new();

    /// <summary>Record <paramref name="hash"/> for <paramref name="scope"/> and say
    /// whether it equals the reference: <paramref name="clientHash"/> if given,
    /// else the hash this tracker saw last for the scope.</summary>
    internal bool Check(string scope, string hash, string? clientHash)
    {
        lock (_gate)
        {
            bool same = clientHash != null
                ? string.Equals(clientHash, hash, StringComparison.OrdinalIgnoreCase)
                : _last.TryGetValue(scope, out var prev) && prev.Hash == hash;
            _last[scope] = (hash, ++_seq);
            if (_last.Count > capacity) _last.Remove(_last.MinBy(p => p.Value.Seq).Key);
            return same;
        }
    }

    internal void Forget(string scope) { lock (_gate) _last.Remove(scope); }
    internal int Count { get { lock (_gate) return _last.Count; } }
}
