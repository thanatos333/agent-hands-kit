using DesktopAgent;
using System.Text.Json.Nodes;
using Item = DesktopAgent.SnapshotDelta.Item;
using Scope = DesktopAgent.SnapshotDelta.Scope;

/// <summary>Speed-adopt item 2: the v2 change list (add/set/del) must leave a
/// client mirror identical to the v1 full-row delta, to the server's own
/// mirror, and keep every surviving element on its id through the Phase-2
/// style adversarial cases (index shift, swap, rename, duplicates, removal).</summary>
internal static class SnapshotChangesTests
{
    private static Dictionary<string, JsonObject> Full(JsonObject res) =>
        res["elements"]!.AsArray().Select(e => e!.DeepClone().AsObject()).ToDictionary(e => (string)e["id"]!);

    private static void ApplyV1(Dictionary<string, JsonObject> m, JsonObject res)
    {
        if ((string?)res["mode"] == "full") { m.Clear(); foreach (var (k, v) in Full(res)) m[k] = v; return; }
        foreach (var r in res["added"]!.AsArray().Concat(res["changed"]!.AsArray()))
            m[(string)r!["id"]!] = r.DeepClone().AsObject();
        foreach (var id in res["removed"]!.AsArray()) m.Remove((string)id!);
    }

    private static void ApplyV2(Dictionary<string, JsonObject> m, JsonObject res)
    {
        if ((string?)res["mode"] == "full") { m.Clear(); foreach (var (k, v) in Full(res)) m[k] = v; return; }
        foreach (var opNode in res["changes"]!.AsArray())
        {
            var op = opNode!.AsObject();
            string id = (string)op["id"]!;
            switch ((string?)op["op"])
            {
                case "add":
                    var row = op.DeepClone().AsObject();
                    row.Remove("op"); row.Remove("new");
                    m[id] = row; break;
                case "set":
                    var cur = m[id];
                    if (op["set"] is JsonObject set) foreach (var (k, v) in set) cur[k] = v?.DeepClone();
                    if (op["unset"] is JsonArray unset) foreach (var k in unset) cur.Remove((string)k!);
                    if (op.ContainsKey("p")) { if (op["p"] == null) cur.Remove("p"); else cur["p"] = op["p"]!.DeepClone(); }
                    break;
                case "del": m.Remove(id); break;
                default: throw new InvalidOperationException("unknown op");
            }
        }
    }

    private static bool Same(Dictionary<string, JsonObject> a, Dictionary<string, JsonObject> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var o) && JsonNode.DeepEquals(Sorted(kv.Value), Sorted(o)));

    private static JsonObject Sorted(JsonObject o)
    {
        var s = new JsonObject();
        foreach (var (k, v) in o.OrderBy(p => p.Key, StringComparer.Ordinal)) s[k] = v?.DeepClone();
        return s;
    }

    internal static void Run(Action<string, bool> check)
    {
        var v1 = new SnapshotDelta(1000);
        var v2 = new SnapshotDelta(1000);
        var key = new Scope("s", "7", 10, 300, "");
        var m1 = new Dictionary<string, JsonObject>();
        var m2 = new Dictionary<string, JsonObject>();

        Item N(int parent, string name, string runtime = "", string aid = "", string type = "Button") =>
            new(parent, runtime, new JsonObject { ["t"] = parent < 0 ? "Window" : type, ["n"] = name,
                ["aid"] = aid, ["r"] = new JsonArray(1, 2, 3, 4) });
        Item With(Item it, string k, JsonNode v) { var f = it.Fields.DeepClone().AsObject(); f[k] = v; return it with { Fields = f }; }

        // identity of an element = its aid (or runtime) in these scenarios
        Dictionary<string, string> idByIdent = new();
        bool idsStable = true; string idBad = "";
        long v1Bytes = 0, v2Bytes = 0;
        int step = 0;
        void Step(string what, Item[] items, bool reset = false)
        {
            step++;
            var r1 = v1.Apply(key, "p", items, false, reset, out var ids1);
            var r2 = v2.Apply(key, "p", items, false, reset, out var ids2, changeList: true);
            ApplyV1(m1, r1); ApplyV2(m2, r2);
            if ((string?)r1["mode"] == "delta") { v1Bytes += r1.ToJsonString().Length; v2Bytes += r2.ToJsonString().Length; }
            check($"changes {step} {what}: same ids as v1", ids1.SequenceEqual(ids2));
            check($"changes {step} {what}: v2 mirror == v1 mirror", Same(m1, m2));
            var server = v2.Mirror(key)!;
            check($"changes {step} {what}: client mirror == server mirror", Same(m2, Full(server)) &&
                (long?)server["revision"] == (long?)r2["revision"]);
            check($"changes {step} {what}: mirror has every scanned element", m2.Count == items.Length);
            for (int i = 0; i < items.Count(); i++)
            {
                string ident = (items[i].Fields["aid"]?.GetValue<string>() is { Length: > 0 } a ? "aid:" + a : "rt:" + items[i].Runtime);
                if (ident == "rt:") continue;
                if (idByIdent.TryGetValue(ident, out var old) && old != ids2[i] && !reset) { idsStable = false; idBad = $"{what}: {ident} {old}->{ids2[i]}"; }
                idByIdent[ident] = ids2[i];
            }
            if ((string?)r2["mode"] == "delta")
            {
                var ops = r2["changes"]!.AsArray();
                check($"changes {step} {what}: every add is marked new", ops.Where(o => (string?)o!["op"] == "add").All(o => (bool?)o!["new"] == true));
                check($"changes {step} {what}: kept + adds + sets == scanned",
                    (int)r2["kept"]! + ops.Count(o => (string?)o!["op"] is "add" or "set") == items.Length);
            }
        }

        var root = N(-1, "App", "r0");
        var a = N(0, "Save", "ra", "save"); var b = N(0, "Open", "rb", "open"); var c = N(0, "Help", "rc");
        Step("baseline", [root, a, b, c]);
        var n1 = N(0, "New", "rn", "new");
        Step("insert at front shifts every index", [root, n1, a, b, c]);
        Step("swap and move", [root, b, a, n1, c]);
        Step("rename with same aid", [root, b, a with { Fields = N(0, "Save as", "ra", "save").Fields }, n1, c]);
        Step("state-only change (sel)", [root, With(b, "sel", 1), a with { Fields = N(0, "Save as", "ra", "save").Fields }, n1, c]);
        Step("field vanishes (sel unset)", [root, b, a with { Fields = N(0, "Save as", "ra", "save").Fields }, n1, c]);
        Step("remove from the middle", [root, b, n1, c]);
        var d1 = N(0, "Row", "rd1", "", "ListItem"); var d2 = N(0, "Row", "rd2", "", "ListItem");
        Step("duplicate labels", [root, b, n1, c, d1, d2]);
        Step("duplicate labels reordered", [root, b, n1, c, d2, d1]);
        var grp = N(0, "Group", "rg", "grp", "Group");
        Step("child under a group", [root, grp, N(1, "Leaf", "rl", "leaf"), b]);
        Step("group shifted by an insert", [root, N(0, "Top", "rt", "top"), grp, N(2, "Leaf", "rl", "leaf"), b]);
        Step("long value change only", [root, N(0, "Top", "rt", "top"), grp, N(2, "Leaf", "rl", "leaf"), b with { LongValue = "h1" }]);
        Step("long value change again", [root, N(0, "Top", "rt", "top"), grp, N(2, "Leaf", "rl", "leaf"), b with { LongValue = "h2" }]);
        check("changes: ids stick to their element through all adversarial steps" + (idsStable ? "" : " [" + idBad + "]"), idsStable);
        check($"changes: v2 deltas no larger than v1 in total ({v2Bytes} vs {v1Bytes} chars)", v2Bytes <= v1Bytes);

        // a pure state change sends only the changed field
        var s1 = new SnapshotDelta(5000);
        var big = N(0, "A very long button label that repeats", "rx", "x");
        s1.Apply(key, "p", [root, big], false, false, out _, changeList: true);
        var st = s1.Apply(key, "p", [root, With(big, "foc", 1)], false, false, out _, changeList: true);
        var op = st["changes"]![0]!.AsObject();
        check("changes: state change carries only that field",
            (string?)op["op"] == "set" && op["set"]!.AsObject().Count == 1 && (int?)op["set"]!["foc"] == 1 && op["unset"] == null && !op.ContainsKey("p"));
        check("changes: v2 marker on every answer", (int?)st["v"] == 2);
        var idle = s1.Apply(key, "p", [root, With(big, "foc", 1)], false, false, out _, changeList: true);
        check("changes: nothing changed gives an empty list", idle["changes"]!.AsArray().Count == 0 && (int?)idle["kept"] == 2);
        check("changes: mirror of an unknown scope is null", s1.Mirror(key with { Session = "nope" }) == null);
        var trunc = s1.Apply(key, "p", [root], true, false, out _, changeList: true);
        check("changes: truncated scan with vanished rows falls back to a full baseline", (string?)trunc["mode"] == "full" && (int?)trunc["v"] == 2);
    }
}
