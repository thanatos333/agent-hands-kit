using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>RefCore tests: target-id extraction, caller-name rules,
/// TTL bounds, the store's monotonic naming / expiry semantics, link
/// re-resolution matching, and ref-put parsing. No desktop, no UIA:
/// the store clock is injected.</summary>
internal static class RefCoreTests
{
    private static JsonObject Req(string json) => (JsonObject)JsonNode.Parse(json)!;

    internal static void Run(Action<string, bool> check)
    {
        // --- ExtractTargetId
        check("ref target id from comments path",
            RefCore.ExtractTargetId("https://old.reddit.com/r/LocalLLaMA/comments/1yow6x5/after_8_months/") == "1yow6x5");
        check("ref target id from comments path at end",
            RefCore.ExtractTargetId("https://example.com/comments/abc123") == "abc123");
        check("ref target id from query id",
            RefCore.ExtractTargetId("https://example.com/item?id=post-42&x=1") == "post-42");
        check("ref target id none for plain url",
            RefCore.ExtractTargetId("https://example.com/some/page") == null);
        check("ref target id none for empty",
            RefCore.ExtractTargetId("") == null && RefCore.ExtractTargetId(null) == null);
        check("ref target id rejects too-short segment",
            RefCore.ExtractTargetId("https://example.com/comments/ab/") == null);

        // --- ValidateName
        check("ref name ok", RefCore.ValidateName("draft-7") == null && RefCore.ValidateName("c7") == null);
        check("ref name rejects element/evidence shapes",
            RefCore.ValidateName("l12") != null && RefCore.ValidateName("e3") != null &&
            RefCore.ValidateName("v781") != null && RefCore.ValidateName("d4") != null);
        check("ref name rejects uppercase and leading digit",
            RefCore.ValidateName("Draft") != null && RefCore.ValidateName("7draft") != null);
        check("ref name rejects empty and overlong",
            RefCore.ValidateName("") != null && RefCore.ValidateName(new string('a', 33)) != null);

        // --- TTL
        check("ref ttl default", RefCore.ResolveTtlMs(0, out var e0) == RefCore.DefaultTtlMs && e0 == null);
        check("ref ttl bounds ok", RefCore.ResolveTtlMs(1000, out _) == 1000 &&
            RefCore.ResolveTtlMs(RefCore.MaxTtlMs, out _) == RefCore.MaxTtlMs);
        check("ref ttl out of range rejected",
            RefCore.ResolveTtlMs(999, out var e1) == 0 && e1 != null &&
            RefCore.ResolveTtlMs(RefCore.MaxTtlMs + 1, out var e2) == 0 && e2 != null);

        // --- Store: naming, lookup, expiry, no re-binding
        var now = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var store = new RefCore.Store(() => now);
        string n1 = store.AllocateName(), n2 = store.AllocateName();
        check("ref store names are monotonic", n1 == "r1" && n2 == "r2");
        var entry = new RefCore.Entry(n1, RefCore.Kind.Link, "Some thread", "https://example.com/comments/abc123/x/",
            null, "link", "abc123", 123, "Win", now, now.AddMinutes(5));
        store.Add(entry);
        check("ref store lookup active", store.Lookup(n1).Item2 == RefCore.State.Active &&
            store.Lookup(n1).Item1!.TargetId == "abc123");
        check("ref store lookup unknown", store.Lookup("nope").Item2 == RefCore.State.Unknown);
        bool dupThrew = false;
        try { store.Add(entry); } catch (InvalidOperationException) { dupThrew = true; }
        check("ref store duplicate name rejected", dupThrew);
        now = now.AddMinutes(6);
        check("ref store lookup expired after ttl", store.Lookup(n1).Item2 == RefCore.State.Expired);
        bool rebindThrew = false;
        try { store.Add(entry with { ExpiresUtc = now.AddMinutes(5) }); } catch (InvalidOperationException) { rebindThrew = true; }
        check("ref store expired name stays taken (no re-binding)", rebindThrew);
        check("ref store All keeps tombstones", store.All().Count == 1 && store.Count == 1);

        // --- SelectMatch
        var cands = new List<(string, string)>
        {
            ("https://example.com/comments/aaa111/", "Thread A"),
            ("https://example.com/comments/bbb222/", "Thread B"),
        };
        check("ref match single href wins despite changed text",
            RefCore.SelectMatch(cands, "https://example.com/comments/aaa111/", "Thread A (99 comments)") == (0, null));
        check("ref match gone when href absent",
            RefCore.SelectMatch(cands, "https://example.com/comments/zzz999/", "Thread Z").Item2 == "gone");
        var dupCands = new List<(string, string)>
        {
            ("https://example.com/x", "Title link"),
            ("https://example.com/x", "Thumbnail"),
            ("https://example.com/y", "Other"),
        };
        check("ref match narrows duplicates by text",
            RefCore.SelectMatch(dupCands, "https://example.com/x", "Thumbnail") == (1, null));
        check("ref match ambiguous on exact duplicates",
            RefCore.SelectMatch(dupCands, "https://example.com/x", "Title link").Item1 == 0 &&
            RefCore.SelectMatch(new List<(string, string)> { ("https://example.com/x", "Same"), ("https://example.com/x", "Same") },
                "https://example.com/x", "Same").Item2 == "ambiguous");
        check("ref match ambiguous when text matches none of the duplicates",
            RefCore.SelectMatch(dupCands, "https://example.com/x", "Renamed").Item2 == "ambiguous");

        // --- ParsePut
        var (p1, pe1) = RefCore.ParsePut(Req("""{"value":"hello"}"""));
        check("ref-put minimal ok with defaults",
            pe1 == null && p1!.Value == "hello" && p1.Name == null && p1.SubKind == "value" && p1.TtlMs == RefCore.DefaultTtlMs);
        var (p2, pe2) = RefCore.ParsePut(Req("""{"value":"https://example.com/a/very/long/url","name":"target-1","label":"the thread","kind":"url","ttlMs":60000}"""));
        check("ref-put full ok", pe2 == null && p2!.Name == "target-1" && p2.SubKind == "url" && p2.TtlMs == 60000);
        check("ref-put missing value rejected", RefCore.ParsePut(Req("""{"name":"x"}""")).Item2 != null);
        check("ref-put empty value rejected", RefCore.ParsePut(Req("""{"value":""}""")).Item2 != null);
        check("ref-put bad kind rejected", RefCore.ParsePut(Req("""{"value":"v","kind":"secret"}""")).Item2 != null);
        check("ref-put reserved name rejected", RefCore.ParsePut(Req("""{"value":"v","name":"l12"}""")).Item2 != null);
        check("ref-put ttl out of range rejected", RefCore.ParsePut(Req("""{"value":"v","ttlMs":5}""")).Item2 != null);
        check("ref-put non-string value rejected", RefCore.ParsePut(Req("""{"value":42}""")).Item2 != null);

        // --- ParseRefName
        check("ref name parse ok", RefCore.ParseRefName(Req("""{"ref":"r7"}""")).Item1 == "r7");
        check("ref name parse missing rejected", RefCore.ParseRefName(Req("""{}""")).Item2 != null);
    }
}
