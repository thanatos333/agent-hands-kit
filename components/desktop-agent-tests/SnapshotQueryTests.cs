using DesktopAgent;

internal static class SnapshotQueryTests
{
    internal static void Run(Action<string,bool> check)
    {
        static Dictionary<string, object> R(string id, string t, string n = "", string aid = "", string val = "", string p = "") {
            var d = new Dictionary<string, object> { ["id"] = id, ["t"] = t, ["r"] = new[] { 1, 2, 3, 4 } };
            if (p.Length > 0) { d["p"] = p; d["d"] = 2; }
            if (n.Length > 0) d["n"] = n;
            if (aid.Length > 0) d["aid"] = aid;
            if (val.Length > 0) d["val"] = val;
            return d;
        }
        bool Throws(Action a) { try { a(); return false; } catch (ArgumentException) { return true; } }

        // --- Parse
        check("query: no query and no role is a normal snapshot", SnapshotQuery.Parse(null, null, null) == null);
        check("query: limit alone is rejected", Throws(() => SnapshotQuery.Parse(null, null, 5)));
        check("query: blank query is rejected", Throws(() => SnapshotQuery.Parse("   ", null, null)));
        check("query: overlong query is rejected", Throws(() => SnapshotQuery.Parse(new string('x', 201), null, null)));
        check("query: empty role list is rejected", Throws(() => SnapshotQuery.Parse(null, " , ", null)));
        check("query: limit 0 and over max are rejected",
            Throws(() => SnapshotQuery.Parse("a", null, 0)) && Throws(() => SnapshotQuery.Parse("a", null, SnapshotQuery.MaxLimit + 1)));
        var spec = SnapshotQuery.Parse("  save  as ", "Button, MenuItem", null)!;
        check("query: terms split on whitespace, roles on commas, default limit",
            spec.Terms.SequenceEqual(["save", "as"]) && spec.Roles.SequenceEqual(["Button", "MenuItem"]) && spec.Limit == SnapshotQuery.DefaultLimit);

        // --- Matches
        var tree = new List<Dictionary<string, object>>
        {
            R("e1", "Window", "Untitled - Notepad"),
            R("e2", "MenuItem", "File", p: "e1"),
            R("e3", "MenuItem", "Save As...", p: "e2"),
            R("e4", "Button", "Save", aid: "btnSave", p: "e1"),
            R("e5", "Edit", "", aid: "fileName", val: "report-SAVE.txt", p: "e1"),
            R("e6", "Text", "Saved drafts", p: "e1"),
            R("e7", "Button", "Cancel", p: "e1"),
        };
        List<string> Ids(SnapshotQuery.Spec s) => tree.Where(e => SnapshotQuery.Matches(s, e)).Select(e => (string)e["id"]).ToList();
        check("match: case-insensitive substring over name, aid and value",
            Ids(SnapshotQuery.Parse("save", null, null)!).SequenceEqual(["e3", "e4", "e5", "e6"]));
        check("match: every term must occur",
            Ids(SnapshotQuery.Parse("save as", null, null)!).SequenceEqual(["e3"]));
        check("match: role filters by control type, case-insensitive",
            Ids(SnapshotQuery.Parse("save", "button", null)!).SequenceEqual(["e4"]));
        check("match: role alone lists that type",
            Ids(SnapshotQuery.Parse(null, "Button", null)!).SequenceEqual(["e4", "e7"]));
        check("match: automation id is searched", Ids(SnapshotQuery.Parse("btnsave", null, null)!).SequenceEqual(["e4"]));
        check("match: no hit gives an empty list", Ids(SnapshotQuery.Parse("zzz", null, null)!).Count == 0);
        check("match: different terms may hit different fields of one element",
            Ids(SnapshotQuery.Parse("filename report", null, null)!).SequenceEqual(["e5"]));

        // narrowed result == full tree filtered by the same rule (the acceptance invariant)
        var fullHits = tree.Where(e => ((string?)(e.GetValueOrDefault("n") ?? "")).Contains("save", StringComparison.OrdinalIgnoreCase)
            || ((string?)(e.GetValueOrDefault("aid") ?? "")).Contains("save", StringComparison.OrdinalIgnoreCase)
            || ((string?)(e.GetValueOrDefault("val") ?? "")).Contains("save", StringComparison.OrdinalIgnoreCase))
            .Select(e => (string)e["id"]);
        check("match: narrowed ids equal a hand filter of the full tree",
            Ids(SnapshotQuery.Parse("SAVE", null, null)!).SequenceEqual(fullHits));

        // --- Compact
        var c = SnapshotQuery.Compact(tree[2]);
        check("compact: drops parent and depth, keeps id/type/name/rect",
            !c.ContainsKey("p") && !c.ContainsKey("d") && (string)c["id"] == "e3" && (string)c["t"] == "MenuItem" && c.ContainsKey("r"));

        // --- Hash
        IEnumerable<IReadOnlyDictionary<string, object>> V(IEnumerable<Dictionary<string, object>> xs) => xs;
        string h1 = SnapshotQuery.Hash(V(tree)), h2 = SnapshotQuery.Hash(V(tree.Select(e => new Dictionary<string, object>(e))));
        check("hash: 16 lowercase hex chars, stable for equal content", h1.Length == 16 && h1 == h2 && h1 == h1.ToLowerInvariant());
        var renamed = tree.Select(e => new Dictionary<string, object>(e)).ToList();
        renamed[3]["n"] = "Save!";
        check("hash: a renamed element changes the hash", SnapshotQuery.Hash(V(renamed)) != h1);
        var reordered = tree.AsEnumerable().Reverse();
        check("hash: order matters", SnapshotQuery.Hash(V(reordered)) != h1);
        check("hash: extra (truncation / match count) participates", SnapshotQuery.Hash(V(tree), "T") != h1);
        check("hash: empty list is well defined", SnapshotQuery.Hash(V([])).Length == 16);

        // --- UnchangedTracker
        var tr = new UnchangedTracker(capacity: 3);
        check("tracker: first poll of a scope is never unchanged", !tr.Check("w1", "aa", null));
        check("tracker: same hash again is unchanged", tr.Check("w1", "aa", null));
        check("tracker: new hash is changed", !tr.Check("w1", "bb", null));
        check("tracker: scopes are independent", !tr.Check("w2", "bb", null));
        check("tracker: client hash wins over server memory (match)", tr.Check("w1", "cc", "CC"));
        check("tracker: client hash wins over server memory (mismatch)", !tr.Check("w1", "cc", "bb"));
        tr.Check("w3", "x", null); tr.Check("w4", "x", null);
        check("tracker: bounded capacity evicts the oldest scope", tr.Count == 3 && !tr.Check("w2", "bb", null));
        tr.Forget("w4");
        check("tracker: forget drops a scope", !tr.Check("w4", "x", null));
    }
}
