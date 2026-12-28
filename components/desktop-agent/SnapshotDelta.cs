using System.Text.Json.Nodes;

namespace DesktopAgent;

// The server serializes desktop commands. Keep only data, never native UI objects.
internal sealed class SnapshotDelta
{
    internal readonly record struct Scope(string Session, string Window, int Depth, int Max, string Region);
    internal sealed record Item(int Parent, string Runtime, JsonObject Fields, string? LongValue = null);
    private sealed record Saved(string Id, Item Item);
    private sealed record Baseline(string Instance, long Revision, bool Truncated, Saved[] Rows);
    private readonly Dictionary<Scope, Baseline> _history = new();
    private long _clock, _nextId;

    // Revisions start from the wall clock (microseconds, below 2^53) so a client that kept a
    // revision from an earlier server process can never match a baseline of this one.
    internal SnapshotDelta(long? epoch = null) =>
        _clock = epoch ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    private static string Field(Item item, string key) => item.Fields[key]?.GetValue<string>() ?? "";

    // Most polls either change nothing or only change state. When every
    // identity component is still aligned, skip building per-parent indexes.
    private static bool SameOrder(Saved[] previous, IReadOnlyList<Item> items)
    {
        if (previous.Length != items.Count) return false;
        for (int i = 0; i < items.Count; i++)
        {
            var a = previous[i].Item;
            var b = items[i];
            if (a.Parent != b.Parent || a.Runtime != b.Runtime || Field(a,"t") != Field(b,"t") ||
                Field(a,"aid") != Field(b,"aid") || Field(a,"n") != Field(b,"n")) return false;
        }
        return true;
    }

    // IDs are opaque and never recycled across sessions or resets.
    // changeList (speed-adopt item 2, protocol v2): the same matching, answered as
    // one ordered list of operations against the client's mirror instead of
    // full replacement rows: add (whole row, marked new), set (only the fields
    // that differ, unset for fields that vanished, p when the parent id moved)
    // and del. Built in the same pass as v1, so the two can never disagree.
    internal JsonObject Apply(Scope scope, string instance, IReadOnlyList<Item> items,
        bool truncated, bool reset, out string[] ids, long? since = null, bool waiting = false,
        bool changeList = false)
    {
        _history.TryGetValue(scope, out var prior);
        if (prior == null || prior.Instance != instance || prior.Truncated != truncated || reset ||
            (since.HasValue && since != prior.Revision)) prior = null;
        var previous = prior?.Rows ?? [];
        var rows = new Saved[items.Count];
        var used = new bool[previous.Length];
        ids = new string[items.Count];
        var added = new JsonArray();
        var changed = new JsonArray();
        var removed = new JsonArray();

        var matches = new int[items.Count];
        if (prior == null) Array.Fill(matches, -1);
        else if (SameOrder(previous, items))
        {
            for (int i = 0; i < items.Count; i++) matches[i] = i;
            Array.Fill(used, true);
        }
        else MatchTree(previous, items, matches, used);

        // A missing row may simply have moved beyond the scan limit. A
        // complete replacement is safer than claiming the control vanished.
        if (truncated && prior != null && used.Contains(false))
            return Apply(scope, instance, items, truncated, true, out ids, changeList: changeList);
        var ops = new JsonArray();
        int kept = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var old = matches[i] < 0 ? null : previous[matches[i]];
            string id = ids[i] = old?.Id ?? "d" + ++_nextId;
            if (old != null && item.LongValue == old.Item.LongValue &&
                JsonNode.DeepEquals(item.Fields, old.Item.Fields))
            {
                // A sibling insertion may move the parent index even if the
                // visible parent ID and all returned attributes are unchanged.
                rows[i] = item.Parent == old.Item.Parent && item.Runtime == old.Item.Runtime
                    ? old : new(id, item);
                kept++;
                continue;
            }
            rows[i] = new(id, item);
            var row = item.Fields.DeepClone().AsObject();
            row["id"] = id;
            if (item.Parent >= 0) row["p"] = ids[item.Parent];
            (old == null ? added : changed).Add(row);
            if (!changeList || prior == null) continue;
            if (old == null)
            {
                var add = new JsonObject { ["op"] = "add", ["id"] = id };
                if (item.Parent >= 0) add["p"] = ids[item.Parent];
                foreach (var (k, v) in item.Fields) add[k] = v?.DeepClone();
                add["new"] = true;
                ops.Add(add);
            }
            else ops.Add(FieldChange(id, old.Item, item, item.Parent >= 0 ? ids[item.Parent] : null,
                old.Item.Parent >= 0 ? previous[old.Item.Parent].Id : null));
        }
        for (int i = 0; i < previous.Length; i++)
            if (!used[i])
            {
                removed.Add(previous[i].Id);
                if (changeList) ops.Add(new JsonObject { ["op"] = "del", ["id"] = previous[i].Id });
            }

        // Empty intermediate polls must not consume a revision the client
        // never saw. A final timeout is also safe to retry from the same base.
        bool idle = waiting && prior != null && added.Count + changed.Count + removed.Count == 0;
        long revision = idle ? prior!.Revision : ++_clock;
        var result = new JsonObject
        {
            ["v"] = changeList ? 2 : 1, ["mode"] = prior == null ? "full" : "delta",
            ["window"] = scope.Window, ["revision"] = revision
        };
        if (truncated) result["truncated"] = true;
        if (prior == null)
        {
            result["elements"] = added;
        }
        else if (changeList)
        {
            result["base"] = prior.Revision;
            result["changes"] = ops;
            result["kept"] = kept;
        }
        else
        {
            result["base"] = prior.Revision;
            result["added"] = added;
            result["changed"] = changed;
            result["removed"] = removed;
        }
        if (idle) return result;
        _history[scope] = new(instance, revision, truncated, rows);
        if (_history.Count > 16) _history.Remove(_history.MinBy(pair => pair.Value.Revision).Key);
        return result;
    }

    /// <summary>One "set" operation: only fields whose value differs, "unset" for
    /// fields the element no longer carries, "p" when the parent id changed,
    /// valChanged when only the hidden long value (beyond the preview) differs.</summary>
    private static JsonObject FieldChange(string id, Item old, Item now, string? parentNow, string? parentOld)
    {
        var op = new JsonObject { ["op"] = "set", ["id"] = id };
        if (parentNow != parentOld) op["p"] = parentNow;
        var set = new JsonObject();
        foreach (var (k, v) in now.Fields)
            if (!old.Fields.TryGetPropertyValue(k, out var before) || !JsonNode.DeepEquals(v, before))
                set[k] = v?.DeepClone();
        var unset = new JsonArray();
        foreach (var (k, _) in old.Fields)
            if (!now.Fields.ContainsKey(k)) unset.Add(k);
        if (set.Count > 0) op["set"] = set;
        if (unset.Count > 0) op["unset"] = unset;
        if (now.LongValue != old.LongValue) op["valChanged"] = true;
        return op;
    }

    /// <summary>The server's mirror for a scope, as the client should now hold
    /// it: every row with its id and parent id, at the mirror's revision. No UIA
    /// walk: a client that lost its copy re-syncs for free (it may be as old as
    /// the last scan; pass since=revision on the next call to continue).</summary>
    internal JsonObject? Mirror(Scope scope)
    {
        if (!_history.TryGetValue(scope, out var b)) return null;
        var elements = new JsonArray();
        foreach (var r in b.Rows)
        {
            var row = r.Item.Fields.DeepClone().AsObject();
            row["id"] = r.Id;
            if (r.Item.Parent >= 0) row["p"] = b.Rows[r.Item.Parent].Id;
            elements.Add(row);
        }
        var res = new JsonObject { ["v"] = 2, ["mode"] = "mirror", ["window"] = scope.Window,
            ["revision"] = b.Revision, ["elements"] = elements };
        if (b.Truncated) res["truncated"] = true;
        return res;
    }

    // Work within matched parents. Reserve strong matches before attempting
    // weaker ones so a newly inserted sibling cannot steal an existing ID.
    private static void MatchTree(Saved[] previous, IReadOnlyList<Item> items, int[] matches, bool[] used)
    {
        var oldChildren = Enumerable.Range(0, previous.Length).ToLookup(i => previous[i].Item.Parent);
        Array.Fill(matches, -1);
        foreach (var siblings in Enumerable.Range(0, items.Count).GroupBy(i => items[i].Parent))
        {
            int parent = siblings.Key;
            int oldParent = parent < 0 ? -1 : matches[parent];
            if (parent >= 0 && oldParent < 0) continue;
            var candidates = oldChildren[oldParent];
            void Match<TKey>(Func<Item,TKey> key, bool unique) where TKey : notnull
            {
                var available = candidates.Where(i => !used[i]).ToLookup(i =>
                    (Field(previous[i].Item,"t"), key(previous[i].Item)));
                foreach (var group in siblings.Where(i => matches[i] < 0)
                    .GroupBy(i => (Field(items[i],"t"), key(items[i]))))
                {
                    if (group.Key.Item2 is "") continue;
                    var old = available[group.Key];
                    if (unique && (group.Count() != 1 || old.Count() != 1)) continue;
                    foreach (var (i,j) in group.Zip(old)) { matches[i] = j; used[j] = true; }
                }
            }
            if (parent < 0) Match(_ => "root", true);
            else
            {
                Match(item => Field(item,"aid"), true);
                Match(item => item.Runtime, true);
                // Missing or repeated runtime IDs need a tie-breaker. Keep
                // distinct runtimes separate even if the labels coincide.
                Match(item => (item.Runtime, Field(item,"aid"), Field(item,"n")), false);
            }
        }
    }
}

// One top-level request. Pin the first resolved window and revision even
// when the foreground or another client's baseline changes between reads.
internal sealed class SnapshotWait(int timeoutMs)
{
    private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();
    internal long ElapsedMs => (long)System.Diagnostics.Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
    internal nint Window { get; set; }
    internal long? Base { get; private set; }
    internal int DelayMs { get; private set; }
    private int _interval = 50;

    internal void Observe(JsonObject result, long elapsedMs)
    {
        DelayMs = 0;
        if (result["mode"]!.GetValue<string>() != "delta" ||
            result["base"]!.GetValue<long>() != result["revision"]!.GetValue<long>()) return;
        Base = result["base"]!.GetValue<long>();
        if (elapsedMs >= timeoutMs)
        {
            result["timedOut"] = true;
            return;
        }
        DelayMs = (int)Math.Min(_interval, timeoutMs - elapsedMs);
        _interval = Math.Min(400, 2 * _interval);
    }
}
