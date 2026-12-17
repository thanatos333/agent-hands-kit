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

    // IDs are opaque and never recycled across sessions or resets.
    internal JsonObject Apply(Scope scope, string instance, IReadOnlyList<Item> items,
        bool truncated, bool reset, out string[] ids)
    {
        _history.TryGetValue(scope, out var prior);
        if (prior == null || prior.Instance != instance || prior.Truncated != truncated || reset) prior = null;
        var previous = prior?.Rows ?? [];
        var rows = new Saved[items.Count];
        var used = new bool[previous.Length];
        ids = new string[items.Count];
        var added = new JsonArray();
        var changed = new JsonArray();
        var removed = new JsonArray();

        // Work within matched parents. Reserve strong matches before attempting
        // weaker ones so a newly inserted sibling cannot steal an existing ID.
        var oldChildren = Enumerable.Range(0, previous.Length).ToLookup(i => previous[i].Item.Parent);
        var matches = new int[items.Count];
        Array.Fill(matches, -1);
        foreach (var siblings in Enumerable.Range(0, items.Count).GroupBy(i => items[i].Parent))
        {
            int parent = siblings.Key;
            int oldParent = parent < 0 ? -1 : matches[parent];
            if (parent >= 0 && oldParent < 0) continue;
            var candidates = oldChildren[oldParent];
            static string Field(Item item, string key) => item.Fields[key]?.GetValue<string>() ?? "";
            void Match(Func<Item,string> key, bool unique)
            {
                var available = candidates.Where(i => !used[i]).ToLookup(i =>
                    (Field(previous[i].Item,"t"), key(previous[i].Item)));
                foreach (var group in siblings.Where(i => matches[i] < 0)
                    .GroupBy(i => (Field(items[i],"t"), key(items[i]))))
                {
                    if (group.Key.Item2.Length == 0) continue;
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
                // Without a native identity, equal roles and labels are paired
                // in sibling order. Never infer a rename from coordinates alone.
                Match(item => item.Runtime.Length != 0 ? "" :
                    Field(item,"aid").Length + ":" + Field(item,"aid") + Field(item,"n"), false);
            }
        }

        // A missing row may simply have moved beyond the scan limit. A
        // complete replacement is safer than claiming the control vanished.
        if (truncated && prior != null && used.Contains(false))
            return Apply(scope, instance, items, truncated, true, out ids);

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var old = matches[i] < 0 ? null : previous[matches[i]];
            string id = ids[i] = old?.Id ?? "d" + ++_nextId;
            rows[i] = new(id, item);
            if (old != null && item.LongValue == old.Item.LongValue &&
                JsonNode.DeepEquals(item.Fields, old.Item.Fields)) continue;
            var row = item.Fields.DeepClone().AsObject();
            row["id"] = id;
            if (item.Parent >= 0) row["p"] = ids[item.Parent];
            (old == null ? added : changed).Add(row);
        }
        for (int i = 0; i < previous.Length; i++)
            if (!used[i]) removed.Add(previous[i].Id);

        var result = new JsonObject
        {
            ["v"] = 1, ["mode"] = prior == null ? "full" : "delta",
            ["window"] = scope.Window, ["revision"] = ++_clock
        };
        if (truncated) result["truncated"] = true;
        if (prior == null)
        {
            result["elements"] = added;
        }
        else
        {
            result["base"] = prior.Revision;
            result["added"] = added;
            result["changed"] = changed;
            result["removed"] = removed;
        }
        _history[scope] = new(instance, _clock, truncated, rows);
        if (_history.Count > 16) _history.Remove(_history.MinBy(pair => pair.Value.Revision).Key);
        return result;
    }
}
