using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Phase 1 `verify` action: pure semantic verification logic.
/// VerifyOps walks a window's UIA tree into flat Element records plus a
/// completeness flag; this file parses/validates the request and decides
/// pass / fail / unknown for every check. Three-valued discipline:
/// a verdict that rests on absence (no matching element, count of zero,
/// no error banner, a related pair that is not there) is only definite
/// when the walk was complete and no loading indicator was seen --
/// otherwise it degrades to unknown. Unknown is never success.</summary>
internal static class VerifyCore
{
    public enum Verdict { Pass, Fail, Unknown }
    public static string Name(Verdict v) => v switch { Verdict.Pass => "pass", Verdict.Fail => "fail", _ => "unknown" };

    /// <summary>One walked element. Path is the child-index chain from the
    /// root ("0/2/1"); Key adds type/aid/name so appeared-since can tell a
    /// genuinely new element from a re-walked one.</summary>
    public sealed record Element(string Path, string ParentPath, string Type, string Name, string Aid,
        string? Value, string? Href, string? Toggle, bool? Selected, bool Enabled, string? ExpandCollapse,
        int Occurrence = 0)
    {
        public string EffectiveValue => Value ?? Name;
        // Identity for appeared-since: type/aid/name plus the occurrence
        // index among elements sharing that triple, in walk order. The
        // child-index path is deliberately NOT part of the key: a page
        // that rebuilds its tree (inserting a sibling before this
        // element) shifts every later path and would make unchanged
        // elements look newly appeared.
        public string Key => $"{Type}|{Aid}|{Name}|{Occurrence}";
    }

    public sealed record Selector(string? Name, string? NameEquals, string? Aid, string? Type)
    {
        public bool Matches(Element e)
        {
            if (Name != null && !e.Name.Contains(Name, StringComparison.OrdinalIgnoreCase)) return false;
            if (NameEquals != null && !string.Equals(e.Name, NameEquals, StringComparison.OrdinalIgnoreCase)) return false;
            if (Aid != null && !string.Equals(e.Aid, Aid, StringComparison.Ordinal)) return false;
            if (Type != null && !string.Equals(e.Type, Type, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        public string Describe() => string.Join(" ", new[]
        {
            Name != null ? $"name~{Name}" : null, NameEquals != null ? $"name={NameEquals}" : null,
            Aid != null ? $"aid={Aid}" : null, Type != null ? $"type={Type}" : null,
        }.Where(s => s != null));
    }

    public sealed record CheckDef(string Id, string Kind, JsonObject Raw, Selector? Sel);
    /// <summary>A parsed verify request. The Reobs fields carry the
    /// re-observation strategy (ReobsCore): defaults are exactly the
    /// standing behaviour, so a request without "reobs" is unchanged.</summary>
    public sealed record Parsed(List<CheckDef> Checks, string Detail, int TimeoutMs,
        string ReobsStrategy = "current", int ReobsIntervalMs = 250, bool ReobsPresent = false);
    public sealed record CheckResult(string Id, string Kind, Verdict Verdict, string Reason,
        string? Expected, string? Actual, int MatchCount, List<Element> Matches);
    public sealed record Scan(bool Complete, string? IncompleteReason);

    public static readonly string[] Kinds =
    {
        "element-value", "element-state", "document-name", "document-url", "link-target",
        "related-elements", "count", "appeared-since", "persisted", "file-result", "no-error",
    };

    private static readonly string[] SelectorKeys = { "name", "nameEquals", "aid", "type" };

    // ------------------------------------------------------------ parsing
    private static string? Str(JsonObject o, string k, out string? v)
    {
        v = null;
        if (o[k] == null) return null;
        if (o[k] is not JsonValue jv || !jv.TryGetValue<string>(out var s)) return $"{k} must be a string";
        v = s; return null;
    }

    private static string? ParseSelector(JsonObject o, string[] allowedExtra, out Selector sel, string ctx = "check")
    {
        sel = new Selector(null, null, null, null);
        foreach (var kv in o)
            if (!SelectorKeys.Contains(kv.Key) && !allowedExtra.Contains(kv.Key) && kv.Key is not ("id" or "kind"))
                return $"unknown key '{kv.Key}' in {ctx}";
        string? n, ne, aid, ty;
        string? e;
        if ((e = Str(o, "name", out n)) != null) return e;
        if ((e = Str(o, "nameEquals", out ne)) != null) return e;
        if ((e = Str(o, "aid", out aid)) != null) return e;
        if ((e = Str(o, "type", out ty)) != null) return e;
        sel = new Selector(n, ne, aid, ty);
        return null;
    }

    internal static string? ParseNestedSelector(JsonNode? node, out Selector sel, string ctx)
    {
        sel = new Selector(null, null, null, null);
        if (node is not JsonObject o) return $"{ctx} must be an object";
        return ParseSelector(o, Array.Empty<string>(), out sel, ctx);
    }

    private static string? EqContains(JsonObject o, string eqKey = "equals", string containsKey = "contains")
    {
        bool hasEq = o[eqKey] != null, hasC = o[containsKey] != null;
        if (!hasEq && !hasC) return $"one of '{eqKey}'/'{containsKey}' is required";
        string? v;
        if (hasEq && Str(o, eqKey, out v) != null) return $"{eqKey} must be a string";
        if (hasC && Str(o, containsKey, out v) != null) return $"{containsKey} must be a string";
        return null;
    }

    private static string? ValidateCheck(JsonObject o, CheckDef def)
    {
        string kind = def.Kind;
        string? e;
        switch (kind)
        {
            case "element-value":
                if ((e = ParseSelector(o, new[] { "equals", "contains" }, out var s1)) != null) return e;
                if ((e = EqContains(o)) != null) return e;
                return s1.Describe().Length == 0 ? "element-value needs a selector" : null;
            case "persisted":
                if ((e = ParseSelector(o, new[] { "equals", "contains", "reload" }, out var s2)) != null) return e;
                if ((e = EqContains(o)) != null) return e;
                if (o["reload"] != null && (e = ParseNestedSelector(o["reload"], out _, "reload")) != null) return e;
                return s2.Describe().Length == 0 ? "persisted needs a selector" : null;
            case "element-state":
            {
                if ((e = ParseSelector(o, new[] { "state" }, out var s3)) != null) return e;
                if (o["state"] is not JsonObject st) return "element-state needs a 'state' object";
                if (st.Count == 0) return "element-state 'state' must not be empty";
                foreach (var kv in st)
                {
                    if (kv.Key is not ("toggle" or "selected" or "enabled")) return $"unknown state key '{kv.Key}'";
                    if (kv.Key == "toggle" && (kv.Value is not JsonValue tv || !tv.TryGetValue<string>(out var ts) || ts is not ("On" or "Off" or "Indeterminate")))
                        return "state.toggle must be \"On\"/\"Off\"/\"Indeterminate\"";
                    if (kv.Key != "toggle" && (kv.Value is not JsonValue bv || !bv.TryGetValue<bool>(out _)))
                        return $"state.{kv.Key} must be a boolean";
                }
                return s3.Describe().Length == 0 ? "element-state needs a selector" : null;
            }
            case "document-name":
                foreach (var kv in o) if (kv.Key is not ("id" or "kind" or "equals" or "contains")) return $"unknown key '{kv.Key}' in document-name";
                return EqContains(o);
            case "document-url":
                foreach (var kv in o) if (kv.Key is not ("id" or "kind" or "equals" or "contains" or "pathId")) return $"unknown key '{kv.Key}' in document-url";
                if (o["equals"] == null && o["contains"] == null && o["pathId"] == null) return "document-url needs one of 'equals'/'contains'/'pathId'";
                if (o["pathId"] != null && Str(o, "pathId", out _) != null) return "pathId must be a string";
                if (o["equals"] != null || o["contains"] != null) return EqContains(o);
                return null;
            case "link-target":
                if ((e = ParseSelector(o, new[] { "hrefEquals", "hrefContains" }, out var s4)) != null) return e;
                if ((e = EqContains(o, "hrefEquals", "hrefContains")) != null) return e;
                return s4.Describe().Length == 0 ? "link-target needs a selector" : null;
            case "related-elements":
            {
                foreach (var kv in o) if (kv.Key is not ("id" or "kind" or "container" or "author" or "bodyEquals" or "bodyContains")) return $"unknown key '{kv.Key}' in related-elements";
                if ((e = ParseNestedSelector(o["container"], out _, "container")) != null) return e;
                if (o["author"] is not JsonObject au) return "related-elements needs an 'author' object";
                if ((e = EqContains(au)) != null) return $"author: {e}";
                if (o["bodyEquals"] == null && o["bodyContains"] == null) return "related-elements needs 'bodyEquals' or 'bodyContains'";
                if (o["bodyEquals"] != null && Str(o, "bodyEquals", out _) != null) return "bodyEquals must be a string";
                if (o["bodyContains"] != null && Str(o, "bodyContains", out _) != null) return "bodyContains must be a string";
                return null;
            }
            case "count":
            {
                if ((e = ParseSelector(o, new[] { "count" }, out var s5)) != null) return e;
                if (o["count"] is not JsonObject c) return "count needs a 'count' object";
                foreach (var kv in c) if (kv.Key is not ("eq" or "min" or "max")) return $"unknown count key '{kv.Key}'";
                if (c.Count == 0) return "count object must not be empty";
                if (c["eq"] != null && (c["min"] != null || c["max"] != null)) return "count: use 'eq' or 'min'/'max', not both";
                foreach (var k in new[] { "eq", "min", "max" })
                    if (c[k] != null && (c[k] is not JsonValue iv || !iv.TryGetValue<int>(out int n) || n < 0)) return $"count.{k} must be an integer >= 0";
                if (c["min"] != null && c["max"] != null && c["min"]!.GetValue<int>() > c["max"]!.GetValue<int>()) return "count.min exceeds count.max";
                return s5.Describe().Length == 0 ? "count needs a selector" : null;
            }
            case "appeared-since":
                if ((e = ParseSelector(o, new[] { "baseline" }, out var s6)) != null) return e;
                if (Str(o, "baseline", out var b) != null || string.IsNullOrEmpty(b)) return "appeared-since needs a 'baseline' evidenceId string";
                return s6.Describe().Length == 0 ? "appeared-since needs a selector" : null;
            case "file-result":
            {
                foreach (var kv in o) if (kv.Key is not ("id" or "kind" or "path" or "exists" or "contains" or "minSize")) return $"unknown key '{kv.Key}' in file-result";
                if (Str(o, "path", out var p) != null || string.IsNullOrEmpty(p)) return "file-result needs a 'path' string";
                if (o["exists"] != null && (o["exists"] is not JsonValue ev || !ev.TryGetValue<bool>(out _))) return "exists must be a boolean";
                if (o["contains"] != null && Str(o, "contains", out _) != null) return "contains must be a string";
                if (o["minSize"] != null && (o["minSize"] is not JsonValue mv || !mv.TryGetValue<int>(out int ms) || ms < 0)) return "minSize must be an integer >= 0";
                return null;
            }
            case "no-error":
            {
                foreach (var kv in o) if (kv.Key is not ("id" or "kind" or "anyOf")) return $"unknown key '{kv.Key}' in no-error";
                if (o["anyOf"] is not JsonArray arr || arr.Count == 0) return "no-error needs a non-empty 'anyOf' array";
                foreach (var item in arr) if (item is not JsonValue av || !av.TryGetValue<string>(out _)) return "anyOf entries must be strings";
                return null;
            }
            default: return $"unknown kind '{kind}'";
        }
    }

    /// <summary>Parse a whole verify request. Returns (parsed, error).</summary>
    public static (Parsed?, string?) Parse(JsonObject req)
    {
        string detail = "L0";
        if (req["detail"] != null)
        {
            if (req["detail"] is not JsonValue dv || !dv.TryGetValue<string>(out var d)) return (null, "detail must be a string");
            if (d is not ("L0" or "L1" or "L2" or "L3")) return (null, "detail must be L0/L1/L2/L3");
            detail = d;
        }
        int timeoutMs = 0;
        if (req["timeoutMs"] != null)
        {
            if (req["timeoutMs"] is not JsonValue tv || !tv.TryGetValue<int>(out timeoutMs)) return (null, "timeoutMs must be an integer");
            if (timeoutMs < 0 || timeoutMs > 10000) return (null, "timeoutMs must be 0..10000");
        }
        foreach (var kv in req)
            if (kv.Key is not ("action" or "window" or "checks" or "detail" or "timeoutMs" or "owner" or "operationId" or "ctx" or "reobs"))
                return (null, $"unknown key '{kv.Key}' in verify request");
        if (req["checks"] is not JsonArray arr) return (null, "verify needs a 'checks' array");
        if (arr.Count < 1 || arr.Count > 16) return (null, "checks must contain 1..16 entries");
        var checks = new List<CheckDef>();
        var ids = new HashSet<string>();
        foreach (var node in arr)
        {
            if (node is not JsonObject o) return (null, "each check must be an object");
            if (o["id"] is not JsonValue iv || !iv.TryGetValue<string>(out var id) || id.Length == 0) return (null, "each check needs a non-empty string 'id'");
            if (!ids.Add(id)) return (null, $"duplicate check id '{id}'");
            if (o["kind"] is not JsonValue kv2 || !kv2.TryGetValue<string>(out var kind) || kind.Length == 0) return (null, $"check '{id}' needs a 'kind'");
            if (!Kinds.Contains(kind)) return (null, $"check '{id}': unknown kind '{kind}'");
            var def = new CheckDef(id, kind, (JsonObject)o.DeepClone(), null);
            string? err = ValidateCheck(o, def);
            if (err != null) return (null, $"check '{id}': {err}");
            // Re-parse the selector now that validation passed, for evaluation.
            Selector? sel = null;
            if (kind is "element-value" or "element-state" or "link-target" or "count" or "appeared-since" or "persisted")
            {
                var extras = kind switch
                {
                    "element-value" or "persisted" => kind == "persisted" ? new[] { "equals", "contains", "reload" } : new[] { "equals", "contains" },
                    "element-state" => new[] { "state" },
                    "link-target" => new[] { "hrefEquals", "hrefContains" },
                    "count" => new[] { "count" },
                    _ => new[] { "baseline" },
                };
                ParseSelector(o, extras, out var parsedSel);
                sel = parsedSel;
            }
            checks.Add(def with { Sel = sel });
        }
        // Re-observation strategy (learning-and-adjustment v1). The
        // exclusion is explicit: a persisted check that may Invoke a
        // reload can ACT, so its re-check timing stays the standing
        // one — a strategy never reaches an acting check.
        var (strategy, intervalMs, present, reobsErr) = ReobsCore.Parse(req);
        if (reobsErr != null) return (null, reobsErr);
        if (present && strategy != "current" &&
            checks.Any(c => c.Kind == "persisted" && c.Raw["reload"] != null))
            return (null, "reobs strategies do not apply to a persisted check with 'reload' (excluded in v1); omit 'reobs'");
        return (new Parsed(checks, detail, timeoutMs, strategy, intervalMs, present), null);
    }

    // ------------------------------------------------------------ helpers
    public static bool IsLoading(IReadOnlyList<Element> els)
    {
        // Scope to the Document subtree when the window has one: browser
        // chrome outside the document (background tab titles, toolbars --
        // and the Japanese reload button, whose name contains a loading
        // term as a substring) must not poison every absence verdict for
        // the window. Without a Document element (native apps) the whole
        // window is the content area. The bare Japanese term for
        // "loading" is deliberately not used either: it is a substring of
        // the reload button's name; only the "in progress" forms count.
        var doc = els.FirstOrDefault(e => e.Type.Equals("Document", StringComparison.OrdinalIgnoreCase));
        IEnumerable<Element> scope = doc == null || doc.Path.Length == 0
            ? els
            : els.Where(e => e.Path == doc.Path || e.Path.StartsWith(doc.Path + "/", StringComparison.Ordinal));
        return scope.Any(e => e.Name.Contains("loading", StringComparison.OrdinalIgnoreCase)
                  || e.Name.Contains("読み込み中") || e.Name.Contains("読込中"));
    }

    private static bool TextMatch(string actual, JsonObject o, string eqKey = "equals", string containsKey = "contains")
    {
        if (o[eqKey] is JsonValue e && e.TryGetValue<string>(out var eq)) return string.Equals(actual, eq, StringComparison.Ordinal);
        if (o[containsKey] is JsonValue c && c.TryGetValue<string>(out var ct)) return actual.Contains(ct, StringComparison.Ordinal);
        return false;
    }
    private static string? ExpectedOf(JsonObject o, string eqKey = "equals", string containsKey = "contains") =>
        (o[eqKey] as JsonValue)?.GetValue<string>() ?? (o[containsKey] as JsonValue)?.GetValue<string>();

    private static CheckResult AbsentGated(string id, string kind, Scan scan, bool loading, string what)
    {
        if (!scan.Complete) return new(id, kind, Verdict.Unknown, $"scan incomplete ({scan.IncompleteReason}); cannot confirm absence of {what}", null, null, 0, new());
        if (loading) return new(id, kind, Verdict.Unknown, "page shows a loading indicator; absence is not yet decidable", null, null, 0, new());
        return new(id, kind, Verdict.Fail, $"{what} not found (complete scan)", null, null, 0, new());
    }

    private static bool IsUrl(string s) =>
        s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("file://", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> AddressBarAids = new(StringComparer.OrdinalIgnoreCase)
        { "address-bar", "urlbar", "omnibox", "addressbar", "address_bar", "url-bar" };

    /// <summary>document-url source, in spec order: a Document element's own
    /// URL value, then an address-bar-like Edit. Null when no source exists.</summary>
    public static string? FindDocumentUrl(IReadOnlyList<Element> els)
    {
        foreach (var e in els)
            if (e.Type.Equals("Document", StringComparison.OrdinalIgnoreCase) && e.Value != null && IsUrl(e.Value.Trim())) return e.Value.Trim();
        foreach (var e in els)
            if (e.Type.Equals("Edit", StringComparison.OrdinalIgnoreCase) && AddressBarAids.Contains(e.Aid) && IsUrl(e.EffectiveValue.Trim())) return e.EffectiveValue.Trim();
        foreach (var e in els)
            if (e.Type.Equals("Edit", StringComparison.OrdinalIgnoreCase)
                && (e.Name.Contains("Address", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("アドレス"))
                && IsUrl(e.EffectiveValue.Trim())) return e.EffectiveValue.Trim();
        return null;
    }

    // ------------------------------------------------------------ evaluation
    public static List<CheckResult> Evaluate(IReadOnlyList<Element> els, Scan scan, IReadOnlyList<CheckDef> checks,
        Func<string, HashSet<string>?> baselineResolver, string windowName)
    {
        bool loading = IsLoading(els);
        var results = new List<CheckResult>();
        foreach (var def in checks) results.Add(EvaluateOne(els, scan, loading, def, baselineResolver, windowName));
        return results;
    }

    public static Verdict Overall(IReadOnlyList<CheckResult> results) =>
        results.Any(r => r.Verdict == Verdict.Fail) ? Verdict.Fail
        : results.Any(r => r.Verdict == Verdict.Unknown) ? Verdict.Unknown : Verdict.Pass;

    private static CheckResult EvaluateOne(IReadOnlyList<Element> els, Scan scan, bool loading, CheckDef def,
        Func<string, HashSet<string>?> baselineResolver, string windowName)
    {
        var o = def.Raw;
        string id = def.Id, kind = def.Kind;
        List<Element> Matches() => def.Sel == null ? new() : els.Where(e => def.Sel.Matches(e)).ToList();
        switch (kind)
        {
            case "element-value":
            case "persisted":
            {
                var m = Matches();
                if (m.Count == 0) return AbsentGated(id, kind, scan, loading, "element");
                var bad = m.Where(e => !TextMatch(e.EffectiveValue, o)).ToList();
                if (bad.Count == 0) return new(id, kind, Verdict.Pass, "all matching elements have the expected value", ExpectedOf(o), m[0].EffectiveValue, m.Count, m);
                return new(id, kind, Verdict.Fail, $"{bad.Count} of {m.Count} matching elements differ", ExpectedOf(o), bad[0].EffectiveValue, m.Count, m);
            }
            case "element-state":
            {
                var m = Matches();
                if (m.Count == 0) return AbsentGated(id, kind, scan, loading, "element");
                var st = (JsonObject)o["state"]!;
                string? failActual = null;
                foreach (var e in m)
                {
                    if (st["toggle"] != null && !string.Equals(e.Toggle ?? "", st["toggle"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase)) { failActual = $"toggle={e.Toggle ?? "(none)"}"; break; }
                    if (st["selected"] != null && e.Selected != st["selected"]!.GetValue<bool>()) { failActual = $"selected={e.Selected?.ToString() ?? "(none)"}"; break; }
                    if (st["enabled"] != null && e.Enabled != st["enabled"]!.GetValue<bool>()) { failActual = $"enabled={e.Enabled}"; break; }
                }
                if (failActual == null) return new(id, kind, Verdict.Pass, "all matching elements are in the expected state", st.ToJsonString(), null, m.Count, m);
                return new(id, kind, Verdict.Fail, "a matching element is in a different state", st.ToJsonString(), failActual, m.Count, m);
            }
            case "document-name":
            {
                var doc = els.FirstOrDefault(e => e.Type.Equals("Document", StringComparison.OrdinalIgnoreCase));
                string actual = doc?.Name ?? windowName;
                string note = doc == null ? "no Document element; used the window name. " : "";
                bool ok = TextMatch(actual, o);
                return new(id, kind, ok ? Verdict.Pass : Verdict.Fail, note + (ok ? "document name matches" : "document name differs"), ExpectedOf(o), actual, doc != null ? 1 : 0, doc != null ? new() { doc } : new());
            }
            case "document-url":
            {
                string? url = FindDocumentUrl(els);
                if (url == null) return new(id, kind, Verdict.Unknown, "url-source-unavailable", ExpectedOf(o) ?? (o["pathId"] as JsonValue)?.GetValue<string>(), null, 0, new());
                bool ok;
                if (o["pathId"] is JsonValue pid) ok = url.Contains(pid.GetValue<string>(), StringComparison.Ordinal);
                else ok = TextMatch(url, o);
                return new(id, kind, ok ? Verdict.Pass : Verdict.Fail, ok ? "document URL matches" : "document URL differs", ExpectedOf(o) ?? (o["pathId"] as JsonValue)?.GetValue<string>(), url, 1, new());
            }
            case "link-target":
            {
                // Only elements that actually expose a link target take
                // part: a same-named text node is not a link and must not
                // fail (or satisfy) a link check.
                var m = Matches().Where(e => e.Href != null).ToList();
                if (m.Count == 0) return AbsentGated(id, kind, scan, loading, "link element");
                var bad = m.Where(e => !TextMatch(e.Href ?? "", o, "hrefEquals", "hrefContains")).ToList();
                if (bad.Count == 0) return new(id, kind, Verdict.Pass, "all matching links point at the expected target", ExpectedOf(o, "hrefEquals", "hrefContains"), m[0].Href, m.Count, m);
                return new(id, kind, Verdict.Fail, "a matching link points elsewhere", ExpectedOf(o, "hrefEquals", "hrefContains"), bad[0].Href, m.Count, m);
            }
            case "related-elements":
            {
                ParseNestedSelector(o["container"], out var contSel, "container");
                var containers = els.Where(e => contSel.Matches(e)).ToList();
                if (containers.Count == 0) return AbsentGated(id, kind, scan, loading, "container");
                var author = (JsonObject)o["author"]!;
                bool collapsedSeen = false;
                foreach (var c in containers)
                {
                    var desc = els.Where(e => e.Path.StartsWith(c.Path + "/", StringComparison.Ordinal)).ToList();
                    bool hasAuthor = desc.Any(e => TextMatch(e.Name, author) || TextMatch(e.EffectiveValue, author));
                    Element? bodyEl = desc.FirstOrDefault(e => (o["bodyEquals"] != null && (e.Name == o["bodyEquals"]!.GetValue<string>() || e.EffectiveValue == o["bodyEquals"]!.GetValue<string>()))
                        || (o["bodyContains"] != null && (e.Name.Contains(o["bodyContains"]!.GetValue<string>()) || e.EffectiveValue.Contains(o["bodyContains"]!.GetValue<string>()))));
                    bool hasBody = bodyEl != null;
                    if (hasAuthor && hasBody)
                    {
                        // author and body must be different elements
                        bool distinct = desc.Any(a => (TextMatch(a.Name, author) || TextMatch(a.EffectiveValue, author)) && !ReferenceEquals(a, bodyEl));
                        if (distinct) return new(id, kind, Verdict.Pass, "author and body found inside the same container", ExpectedOf(author), null, containers.Count, new() { c });
                    }
                    if (string.Equals(c.ExpandCollapse, "Collapsed", StringComparison.OrdinalIgnoreCase)) collapsedSeen = true;
                }
                if (collapsedSeen) return new(id, kind, Verdict.Unknown, "a matching container is collapsed; its contents are not in the tree", ExpectedOf(author), null, containers.Count, containers);
                if (!scan.Complete) return new(id, kind, Verdict.Unknown, $"scan incomplete ({scan.IncompleteReason}); cannot confirm the pair is absent", ExpectedOf(author), null, containers.Count, containers);
                if (loading) return new(id, kind, Verdict.Unknown, "page shows a loading indicator; absence is not yet decidable", ExpectedOf(author), null, containers.Count, containers);
                return new(id, kind, Verdict.Fail, "no single container holds both the author and the body", ExpectedOf(author), null, containers.Count, containers);
            }
            case "count":
            {
                var m = Matches();
                var c = (JsonObject)o["count"]!;
                int n = m.Count;
                bool over = (c["eq"] != null && n > c["eq"]!.GetValue<int>()) || (c["max"] != null && n > c["max"]!.GetValue<int>());
                if (over) return new(id, kind, Verdict.Fail, $"count {n} already exceeds the bound", c.ToJsonString(), n.ToString(), n, m);
                if (!scan.Complete || loading)
                    return new(id, kind, Verdict.Unknown, !scan.Complete ? $"scan incomplete ({scan.IncompleteReason}); the true count may be higher" : "page shows a loading indicator; the count may still change", c.ToJsonString(), n.ToString(), n, m);
                bool ok = c["eq"] != null ? n == c["eq"]!.GetValue<int>()
                    : (c["min"] == null || n >= c["min"]!.GetValue<int>()) && (c["max"] == null || n <= c["max"]!.GetValue<int>());
                return new(id, kind, ok ? Verdict.Pass : Verdict.Fail, ok ? "count matches" : "count differs", c.ToJsonString(), n.ToString(), n, m);
            }
            case "appeared-since":
            {
                string baselineId = o["baseline"]!.GetValue<string>();
                var baseline = baselineResolver(baselineId);
                if (baseline == null) return new(id, kind, Verdict.Unknown, $"baseline '{baselineId}' not found or expired", baselineId, null, 0, new());
                if (!scan.Complete) return new(id, kind, Verdict.Unknown, $"scan incomplete ({scan.IncompleteReason}); cannot decide what appeared", baselineId, null, 0, new());
                var m = Matches();
                var fresh = m.Where(e => !baseline.Contains(e.Key)).ToList();
                if (fresh.Count > 0) return new(id, kind, Verdict.Pass, "a matching element appeared since the baseline", baselineId, fresh[0].Key, m.Count, fresh);
                return new(id, kind, Verdict.Fail, "no matching element appeared since the baseline (complete scan)", baselineId, null, m.Count, m);
            }
            case "file-result":
                return EvaluateFile(id, o);
            case "no-error":
            {
                var terms = ((JsonArray)o["anyOf"]!).Select(x => x!.GetValue<string>()).ToList();
                var hit = els.FirstOrDefault(e => terms.Any(t => e.Name.Contains(t, StringComparison.OrdinalIgnoreCase)));
                if (hit != null) return new(id, kind, Verdict.Fail, "an error-like element is present", string.Join("|", terms), hit.Name, 1, new() { hit });
                if (!scan.Complete) return new(id, kind, Verdict.Unknown, $"scan incomplete ({scan.IncompleteReason}); cannot confirm no error is present", string.Join("|", terms), null, 0, new());
                if (loading) return new(id, kind, Verdict.Unknown, "page shows a loading indicator; absence is not yet decidable", string.Join("|", terms), null, 0, new());
                return new(id, kind, Verdict.Pass, "no error-like element in a complete scan", string.Join("|", terms), null, 0, new());
            }
            default:
                return new(id, kind, Verdict.Unknown, $"unhandled kind '{kind}'", null, null, 0, new());
        }
    }

    /// <summary>file-result: the file system is not part of the UIA scan, so
    /// this verdict is definite regardless of scan completeness.</summary>
    public static CheckResult EvaluateFile(string id, JsonObject o)
    {
        string path = Environment.ExpandEnvironmentVariables(o["path"]!.GetValue<string>());
        bool expectExists = o["exists"] == null || o["exists"]!.GetValue<bool>();
        bool exists = File.Exists(path);
        if (!expectExists)
            return new(id, "file-result", exists ? Verdict.Fail : Verdict.Pass, exists ? "file exists but should not" : "file absent as expected", path, exists ? "exists" : "absent", 0, new());
        if (!exists) return new(id, "file-result", Verdict.Fail, "file does not exist", path, "absent", 0, new());
        long size = new FileInfo(path).Length;
        if (o["minSize"] != null && size < o["minSize"]!.GetValue<int>())
            return new(id, "file-result", Verdict.Fail, "file is smaller than minSize", o["minSize"]!.GetValue<int>().ToString(), size.ToString(), 0, new());
        if (o["contains"] != null)
        {
            string content;
            try { content = File.ReadAllText(path); } catch (Exception ex) { return new(id, "file-result", Verdict.Unknown, $"file could not be read: {ex.Message}", path, null, 0, new()); }
            if (!content.Contains(o["contains"]!.GetValue<string>(), StringComparison.Ordinal))
                return new(id, "file-result", Verdict.Fail, "file does not contain the expected text", o["contains"]!.GetValue<string>(), $"{size} bytes", 0, new());
        }
        return new(id, "file-result", Verdict.Pass, "file matches", path, $"{size} bytes", 0, new());
    }

    // ------------------------------------------------------------ response (staged disclosure)
    private static JsonObject Brief(Element e) => new()
    {
        ["type"] = e.Type, ["name"] = e.Name, ["aid"] = e.Aid,
        ["value"] = e.EffectiveValue, ["path"] = e.Path,
    };

    public static JsonObject BuildResponse(IReadOnlyList<Element> els, IReadOnlyList<CheckResult> results,
        string detail, string evidenceId, bool timedOut)
    {
        var overall = Overall(results);
        var checksObj = new JsonObject();
        foreach (var r in results) checksObj[r.Id] = Name(r.Verdict);
        var data = new JsonObject { ["verdict"] = Name(overall), ["checks"] = checksObj, ["evidenceId"] = evidenceId };
        if (timedOut) data["timedOut"] = true;
        int level = detail switch { "L1" => 1, "L2" => 2, "L3" => 3, _ => 0 };
        bool wantDetails = level >= 1 || overall != Verdict.Pass;
        if (wantDetails)
        {
            var details = new JsonObject();
            foreach (var r in results)
            {
                var d = new JsonObject { ["verdict"] = Name(r.Verdict), ["reason"] = r.Reason, ["matchCount"] = r.MatchCount };
                if (r.Expected != null) d["expected"] = r.Expected;
                if (r.Actual != null) d["actual"] = r.Actual;
                details[r.Id] = d;
            }
            data["details"] = details;
        }
        if (level >= 2)
        {
            var ctx = new JsonObject();
            foreach (var r in results)
                ctx[r.Id] = new JsonArray(r.Matches.Take(5).Select(m => (JsonNode)Brief(m)).ToArray());
            data["context"] = ctx;
        }
        if (level >= 3)
        {
            var tree = new JsonObject();
            foreach (var r in results)
            {
                var rows = new List<JsonNode>();
                var seen = new HashSet<string>();
                foreach (var m in r.Matches.Take(3))
                {
                    foreach (var e in els)
                    {
                        bool ancestor = m.Path.StartsWith(e.Path + "/", StringComparison.Ordinal) || e.Path == "";
                        bool sibling = e.ParentPath == m.ParentPath && e.Path != m.Path;
                        if ((ancestor || sibling || e.Path == m.Path) && seen.Add(e.Path)) rows.Add(Brief(e));
                        if (rows.Count >= 20) break;
                    }
                    if (rows.Count >= 20) break;
                }
                tree[r.Id] = new JsonArray(rows.ToArray());
            }
            data["tree"] = tree;
        }
        return data;
    }
}
