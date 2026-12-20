using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>VerifyCore tests: request parsing, the three-valued verdict
/// algebra, and the absence gates (incomplete scan / loading indicator
/// turn absence-based verdicts into unknown, never into pass or fail).
/// No desktop, no UIA: elements are hand-built records.</summary>
internal static class VerifyCoreTests
{
    private static VerifyCore.Element E(string path, string type, string name, string aid = "", string? value = null,
        string? toggle = null, bool? selected = null, bool enabled = true, string? expand = null, string? href = null) =>
        new(path, path.Contains('/') ? path[..path.LastIndexOf('/')] : "", type, name, aid, value, href, toggle, selected, enabled, expand);

    private static JsonObject Req(string json) => (JsonObject)JsonNode.Parse(json)!;
    private static (VerifyCore.Parsed?, string?) Parse(string checks, string extra = "") =>
        VerifyCore.Parse(Req($"{{\"action\":\"verify\",\"checks\":{checks}{extra}}}"));
    private static List<VerifyCore.CheckResult> Eval(List<VerifyCore.Element> els, bool complete, string checks,
        Func<string, HashSet<string>?>? baseline = null, string windowName = "Win")
    {
        var (p, err) = Parse(checks);
        if (err != null) throw new InvalidOperationException(err);
        return VerifyCore.Evaluate(els, new VerifyCore.Scan(complete, complete ? null : "node-limit"), p!.Checks,
            baseline ?? (_ => null), windowName);
    }
    private static VerifyCore.Verdict V(List<VerifyCore.CheckResult> r, int i = 0) => r[i].Verdict;

    internal static void Run(Action<string, bool> check)
    {
        // --- parsing: unknown kind, missing required, duplicate id, ranges
        check("verify parse unknown kind rejected", Parse("[{\"id\":\"a\",\"kind\":\"nope\"}]").Item2?.Contains("unknown kind") == true);
        check("verify parse missing id rejected", Parse("[{\"kind\":\"document-name\",\"equals\":\"x\"}]").Item2 != null);
        check("verify parse duplicate id rejected", Parse("[{\"id\":\"a\",\"kind\":\"document-name\",\"equals\":\"x\"},{\"id\":\"a\",\"kind\":\"document-name\",\"equals\":\"y\"}]").Item2?.Contains("duplicate") == true);
        check("verify parse empty checks rejected", Parse("[]").Item2 != null);
        check("verify parse 17 checks rejected", Parse("[" + string.Join(",", Enumerable.Range(1, 17).Select(i => $"{{\"id\":\"c{i}\",\"kind\":\"document-name\",\"equals\":\"x\"}}")) + "]").Item2 != null);
        check("verify parse element-value needs equals/contains", Parse("[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"f\"}]").Item2 != null);
        check("verify parse element-value needs selector", Parse("[{\"id\":\"a\",\"kind\":\"element-value\",\"equals\":\"x\"}]").Item2 != null);
        check("verify parse unknown check key rejected", Parse("[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"f\",\"equals\":\"x\",\"bogus\":1}]").Item2?.Contains("unknown key") == true);
        check("verify parse detail out of range rejected", Parse("[{\"id\":\"a\",\"kind\":\"document-name\",\"equals\":\"x\"}]", ",\"detail\":\"L9\"").Item2 != null);
        check("verify parse timeout out of range rejected", Parse("[{\"id\":\"a\",\"kind\":\"document-name\",\"equals\":\"x\"}]", ",\"timeoutMs\":10001").Item2 != null);
        check("verify parse negative timeout rejected", Parse("[{\"id\":\"a\",\"kind\":\"document-name\",\"equals\":\"x\"}]", ",\"timeoutMs\":-1").Item2 != null);
        check("verify parse state bad toggle rejected", Parse("[{\"id\":\"a\",\"kind\":\"element-state\",\"aid\":\"t\",\"state\":{\"toggle\":\"Maybe\"}}]").Item2 != null);
        check("verify parse count eq+min rejected", Parse("[{\"id\":\"a\",\"kind\":\"count\",\"aid\":\"i\",\"count\":{\"eq\":1,\"min\":0}}]").Item2 != null);
        check("verify parse no-error empty anyOf rejected", Parse("[{\"id\":\"a\",\"kind\":\"no-error\",\"anyOf\":[]}]").Item2 != null);
        check("verify parse valid request ok", Parse("[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"f\",\"equals\":\"x\"}]", ",\"detail\":\"L2\",\"timeoutMs\":500").Item1 is { Detail: "L2", TimeoutMs: 500 });

        // --- three-valued composition
        {
            var pass = new VerifyCore.CheckResult("a", "k", VerifyCore.Verdict.Pass, "", null, null, 0, new());
            var fail = pass with { Verdict = VerifyCore.Verdict.Fail };
            var unk = pass with { Verdict = VerifyCore.Verdict.Unknown };
            check("verify overall all pass", VerifyCore.Overall(new[] { pass, pass }) == VerifyCore.Verdict.Pass);
            check("verify overall fail wins over unknown", VerifyCore.Overall(new[] { unk, fail }) == VerifyCore.Verdict.Fail);
            check("verify overall unknown propagates", VerifyCore.Overall(new[] { pass, unk }) == VerifyCore.Verdict.Unknown);
        }

        // --- element-value: all matching elements must satisfy
        {
            var els = new List<VerifyCore.Element> { E("0", "Edit", "Field", "f", "hello"), E("1", "Edit", "Field2", "f", "bye") };
            var r = Eval(els, true, "[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"f\",\"equals\":\"hello\"}]");
            check("verify element-value one mismatch fails", V(r) == VerifyCore.Verdict.Fail && r[0].MatchCount == 2);
            var els2 = new List<VerifyCore.Element> { E("0", "Edit", "Field", "f", "hello"), E("1", "Edit", "Field2", "f", "hello") };
            check("verify element-value all match passes", V(Eval(els2, true, "[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"f\",\"equals\":\"hello\"}]")) == VerifyCore.Verdict.Pass);
            check("verify element-value falls back to Name", V(Eval(new() { E("0", "Text", "Shown") }, true, "[{\"id\":\"a\",\"kind\":\"element-value\",\"name\":\"Shown\",\"equals\":\"Shown\"}]")) == VerifyCore.Verdict.Pass);
            check("verify element-value contains", V(Eval(els2, true, "[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"f\",\"contains\":\"ell\"}]")) == VerifyCore.Verdict.Pass);
        }

        // --- absence gates
        {
            var none = new List<VerifyCore.Element> { E("0", "Text", "Other") };
            check("verify missing element complete scan fails", V(Eval(none, true, "[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"zzz\",\"equals\":\"x\"}]")) == VerifyCore.Verdict.Fail);
            check("verify missing element incomplete scan unknown", V(Eval(none, false, "[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"zzz\",\"equals\":\"x\"}]")) == VerifyCore.Verdict.Unknown);
            check("verify count eq0 incomplete unknown", V(Eval(none, false, "[{\"id\":\"a\",\"kind\":\"count\",\"aid\":\"item\",\"count\":{\"eq\":0}}]")) == VerifyCore.Verdict.Unknown);
            check("verify count eq0 complete passes", V(Eval(none, true, "[{\"id\":\"a\",\"kind\":\"count\",\"aid\":\"item\",\"count\":{\"eq\":0}}]")) == VerifyCore.Verdict.Pass);
            check("verify count eq0 complete with items fails", V(Eval(new() { E("0", "Text", "i", "item") }, true, "[{\"id\":\"a\",\"kind\":\"count\",\"aid\":\"item\",\"count\":{\"eq\":0}}]")) == VerifyCore.Verdict.Fail);
            check("verify no-error incomplete unknown", V(Eval(none, false, "[{\"id\":\"a\",\"kind\":\"no-error\",\"anyOf\":[\"Error\"]}]")) == VerifyCore.Verdict.Unknown);
            check("verify no-error complete passes", V(Eval(none, true, "[{\"id\":\"a\",\"kind\":\"no-error\",\"anyOf\":[\"Error\"]}]")) == VerifyCore.Verdict.Pass);
            check("verify no-error hit fails even incomplete", V(Eval(new() { E("0", "Text", "Error: boom") }, false, "[{\"id\":\"a\",\"kind\":\"no-error\",\"anyOf\":[\"Error\"]}]")) == VerifyCore.Verdict.Fail);
            var loading = new List<VerifyCore.Element> { E("0", "Text", "Loading...") };
            check("verify loading blocks count eq0", V(Eval(loading, true, "[{\"id\":\"a\",\"kind\":\"count\",\"aid\":\"item\",\"count\":{\"eq\":0}}]")) == VerifyCore.Verdict.Unknown);
            check("verify loading blocks no-error", V(Eval(loading, true, "[{\"id\":\"a\",\"kind\":\"no-error\",\"anyOf\":[\"Error\"]}]")) == VerifyCore.Verdict.Unknown);
            check("verify loading blocks missing element", V(Eval(loading, true, "[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"zzz\",\"equals\":\"x\"}]")) == VerifyCore.Verdict.Unknown);
            check("verify count over max fails even incomplete", V(Eval(new() { E("0", "Text", "a", "item"), E("1", "Text", "b", "item") }, false, "[{\"id\":\"a\",\"kind\":\"count\",\"aid\":\"item\",\"count\":{\"max\":1}}]")) == VerifyCore.Verdict.Fail);
            check("verify count min/max complete", V(Eval(new() { E("0", "Text", "a", "item"), E("1", "Text", "b", "item") }, true, "[{\"id\":\"a\",\"kind\":\"count\",\"aid\":\"item\",\"count\":{\"min\":1,\"max\":3}}]")) == VerifyCore.Verdict.Pass);
        }

        // --- element-state
        {
            var els = new List<VerifyCore.Element> { E("0", "CheckBox", "Opt", "t", null, toggle: "On", enabled: true) };
            check("verify element-state toggle on passes", V(Eval(els, true, "[{\"id\":\"a\",\"kind\":\"element-state\",\"aid\":\"t\",\"state\":{\"toggle\":\"On\",\"enabled\":true}}]")) == VerifyCore.Verdict.Pass);
            check("verify element-state toggle off fails", V(Eval(els, true, "[{\"id\":\"a\",\"kind\":\"element-state\",\"aid\":\"t\",\"state\":{\"toggle\":\"Off\"}}]")) == VerifyCore.Verdict.Fail);
        }

        // --- document-name / document-url
        {
            var els = new List<VerifyCore.Element> { E("0", "Document", "My Page") };
            check("verify document-name passes", V(Eval(els, true, "[{\"id\":\"a\",\"kind\":\"document-name\",\"equals\":\"My Page\"}]")) == VerifyCore.Verdict.Pass);
            check("verify document-name window fallback", V(Eval(new(), true, "[{\"id\":\"a\",\"kind\":\"document-name\",\"equals\":\"Win\"}]", windowName: "Win")) == VerifyCore.Verdict.Pass);
            var withBar = new List<VerifyCore.Element> { E("0", "Edit", "Address bar", "address-bar", "https://example.com/post/abc123") };
            check("verify document-url pathId via address bar", V(Eval(withBar, true, "[{\"id\":\"a\",\"kind\":\"document-url\",\"pathId\":\"abc123\"}]")) == VerifyCore.Verdict.Pass);
            check("verify document-url no source unknown", V(Eval(new(), true, "[{\"id\":\"a\",\"kind\":\"document-url\",\"pathId\":\"x\"}]")) == VerifyCore.Verdict.Unknown);
            var docUrl = new List<VerifyCore.Element> { E("0", "Document", "T", "", "https://example.com/a") };
            check("verify document-url from document value", V(Eval(docUrl, true, "[{\"id\":\"a\",\"kind\":\"document-url\",\"contains\":\"example.com\"}]")) == VerifyCore.Verdict.Pass);
        }

        // --- link-target
        {
            var els = new List<VerifyCore.Element> { E("0", "Hyperlink", "comments", "", null, href: "https://x/1") };
            check("verify link-target passes", V(Eval(els, true, "[{\"id\":\"a\",\"kind\":\"link-target\",\"name\":\"comments\",\"hrefContains\":\"/1\"}]")) == VerifyCore.Verdict.Pass);
            check("verify link-target fails", V(Eval(els, true, "[{\"id\":\"a\",\"kind\":\"link-target\",\"name\":\"comments\",\"hrefEquals\":\"https://x/2\"}]")) == VerifyCore.Verdict.Fail);
        }

        // --- related-elements: same container only
        {
            var same = new List<VerifyCore.Element>
            {
                E("0", "Group", "comment"), E("0/0", "Text", "alice"), E("0/1", "Text", "hello body"),
                E("1", "Group", "comment"), E("1/0", "Text", "bob"), E("1/1", "Text", "other"),
            };
            string chk = "[{\"id\":\"a\",\"kind\":\"related-elements\",\"container\":{\"name\":\"comment\"},\"author\":{\"equals\":\"alice\"},\"bodyContains\":\"hello\"}]";
            check("verify related same container passes", V(Eval(same, true, chk)) == VerifyCore.Verdict.Pass);
            var split = new List<VerifyCore.Element>
            {
                E("0", "Group", "comment"), E("0/0", "Text", "alice"), E("0/1", "Text", "other"),
                E("1", "Group", "comment"), E("1/0", "Text", "bob"), E("1/1", "Text", "hello body"),
            };
            check("verify related split across containers fails", V(Eval(split, true, chk)) == VerifyCore.Verdict.Fail);
            check("verify related no container incomplete unknown", V(Eval(new(), false, chk)) == VerifyCore.Verdict.Unknown);
            var collapsed = new List<VerifyCore.Element> { E("0", "Group", "comment", expand: "Collapsed") };
            check("verify related collapsed container unknown", V(Eval(collapsed, true, chk)) == VerifyCore.Verdict.Unknown);
        }

        // --- appeared-since
        {
            var before = new List<VerifyCore.Element> { E("0", "Text", "old", "item") };
            var baselineKeys = before.Select(e => e.Key).ToHashSet();
            Func<string, HashSet<string>?> resolver = id => id == "v1" ? baselineKeys : null;
            var after = new List<VerifyCore.Element> { E("0", "Text", "old", "item"), E("1", "Text", "new", "item") };
            string chk = "[{\"id\":\"a\",\"kind\":\"appeared-since\",\"baseline\":\"v1\",\"aid\":\"item\"}]";
            check("verify appeared-since new element passes", V(Eval(after, true, chk, resolver)) == VerifyCore.Verdict.Pass);
            check("verify appeared-since nothing new fails", V(Eval(before, true, chk, resolver)) == VerifyCore.Verdict.Fail);
            check("verify appeared-since unknown baseline unknown", V(Eval(after, true, "[{\"id\":\"a\",\"kind\":\"appeared-since\",\"baseline\":\"v99\",\"aid\":\"item\"}]", resolver)) == VerifyCore.Verdict.Unknown);
            check("verify appeared-since incomplete unknown", V(Eval(after, false, chk, resolver)) == VerifyCore.Verdict.Unknown);
        }

        // --- acceptance fixes (2026-12-20): loading scope, link href
        // filter, file:// document URLs, occurrence identity keys
        {
            // A browser window whose reload button (its Japanese name
            // contains a loading term as a substring) sits OUTSIDE the
            // Document must not gate absence verdicts; a loading label
            // INSIDE the document still must.
            var page = new List<VerifyCore.Element>
            {
                E("0/0", "Button", "\u518d\u8aad\u307f\u8fbc\u307f"),
                E("0/1", "Document", "Page"),
                E("0/1/0", "Text", "hello"),
            };
            check("verify loading gate ignores browser chrome outside document",
                V(Eval(page, true, "[{\"id\":\"a\",\"kind\":\"no-error\",\"anyOf\":[\"Error\"]}]")) == VerifyCore.Verdict.Pass);
            var loadingPage = new List<VerifyCore.Element>
            {
                E("0/0", "Button", "\u518d\u8aad\u307f\u8fbc\u307f"),
                E("0/1", "Document", "Page"),
                E("0/1/0", "Text", "Loading..."),
            };
            check("verify loading gate still applies inside document",
                V(Eval(loadingPage, true, "[{\"id\":\"a\",\"kind\":\"no-error\",\"anyOf\":[\"Error\"]}]")) == VerifyCore.Verdict.Unknown);
            check("verify reload button name alone is not a loading indicator",
                V(Eval(new List<VerifyCore.Element> { E("0", "Button", "\u518d\u8aad\u307f\u8fbc\u307f") }, true,
                    "[{\"id\":\"a\",\"kind\":\"no-error\",\"anyOf\":[\"Error\"]}]")) == VerifyCore.Verdict.Pass);
            // link-target: a same-named text node is not a link.
            var links = new List<VerifyCore.Element>
            {
                E("0", "Hyperlink", "264 comments", "", null, href: "https://x/1"),
                E("1", "Text", "264 comments"),
            };
            check("verify link-target ignores same-named text nodes",
                V(Eval(links, true, "[{\"id\":\"a\",\"kind\":\"link-target\",\"nameEquals\":\"264 comments\",\"hrefContains\":\"x/1\"}]")) == VerifyCore.Verdict.Pass);
            // document-url: file:// pages are verifiable.
            var fileDoc = new List<VerifyCore.Element> { E("0", "Document", "T", "", "file:///C:/pages/a.html") };
            check("verify document-url accepts file URLs",
                V(Eval(fileDoc, true, "[{\"id\":\"a\",\"kind\":\"document-url\",\"pathId\":\"a\"}]")) == VerifyCore.Verdict.Pass);
            // appeared-since: identity keys ignore tree position; a second
            // element with the same type/aid/name is a new occurrence.
            var before = new List<VerifyCore.Element> { E("0", "Text", "item-1") };
            var keys = before.Select(e => e.Key).ToHashSet();
            Func<string, HashSet<string>?> res = id => id == "v1" ? keys : null;
            var shifted = new List<VerifyCore.Element> { E("0", "Group", "comment"), E("1", "Text", "item-1") };
            check("verify appeared-since path shift is not an appearance",
                V(Eval(shifted, true, "[{\"id\":\"a\",\"kind\":\"appeared-since\",\"baseline\":\"v1\",\"name\":\"item-1\"}]", res)) == VerifyCore.Verdict.Fail);
            var duplicated = new List<VerifyCore.Element> { E("0", "Text", "item-1"), E("1", "Text", "item-1") with { Occurrence = 1 } };
            check("verify appeared-since new occurrence passes",
                V(Eval(duplicated, true, "[{\"id\":\"a\",\"kind\":\"appeared-since\",\"baseline\":\"v1\",\"name\":\"item-1\"}]", res)) == VerifyCore.Verdict.Pass);
        }

        // --- file-result (real temp file)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "verifycore-test.txt");
            File.WriteAllText(tmp, "hello verify world");
            string esc = tmp.Replace("\\", "\\\\");
            check("verify file-result contains passes", V(Eval(new(), true, $"[{{\"id\":\"a\",\"kind\":\"file-result\",\"path\":\"{esc}\",\"contains\":\"verify\",\"minSize\":5}}]")) == VerifyCore.Verdict.Pass);
            check("verify file-result missing fails", V(Eval(new(), true, $"[{{\"id\":\"a\",\"kind\":\"file-result\",\"path\":\"{esc}.nope\"}}]")) == VerifyCore.Verdict.Fail);
            check("verify file-result absent-as-expected passes incomplete scan", V(Eval(new(), false, $"[{{\"id\":\"a\",\"kind\":\"file-result\",\"path\":\"{esc}.nope\",\"exists\":false}}]")) == VerifyCore.Verdict.Pass);
            File.Delete(tmp);
        }

        // --- staged disclosure shapes
        {
            var els = new List<VerifyCore.Element> { E("0", "Edit", "F", "f", "x") };
            var (p, _) = Parse("[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"f\",\"equals\":\"x\"}]");
            var res = VerifyCore.Evaluate(els, new VerifyCore.Scan(true, null), p!.Checks, _ => null, "Win");
            var l0 = VerifyCore.BuildResponse(els, res, "L0", "v1", false);
            check("verify L0 pass is minimal", l0["details"] == null && l0["context"] == null && l0["verdict"]!.GetValue<string>() == "pass" && l0["evidenceId"]!.GetValue<string>() == "v1");
            var resFail = VerifyCore.Evaluate(els, new VerifyCore.Scan(true, null),
                Parse("[{\"id\":\"a\",\"kind\":\"element-value\",\"aid\":\"f\",\"equals\":\"y\"}]").Item1!.Checks, _ => null, "Win");
            var auto = VerifyCore.BuildResponse(els, resFail, "L0", "v2", false);
            check("verify non-pass auto-includes L1 details", auto["details"] != null && auto["details"]!["a"]!["actual"]!.GetValue<string>() == "x");
            var l2 = VerifyCore.BuildResponse(els, res, "L2", "v3", false);
            check("verify L2 includes context", l2["context"] != null && l2["details"] != null);
            var l3 = VerifyCore.BuildResponse(els, res, "L3", "v4", false);
            check("verify L3 includes tree", l3["tree"] != null && l3["context"] != null);
        }
    }
}
