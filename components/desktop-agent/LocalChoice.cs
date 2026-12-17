using System.Text.Json.Nodes;

namespace DesktopAgent;

// Ordered, bounded alternatives. No recursive programs or implicit fallback.
internal sealed class LocalChoice
{
    internal readonly record struct Case(JsonObject When, JsonObject? Step);
    internal readonly Case[] Cases;
    private readonly int _timeout, _stable;
    internal bool NeedsTarget => Cases.Any(c => c.Step != null && (string?)c.Step["do"] != "noop");

    internal LocalChoice(JsonObject spec, bool acting)
    {
        if (acting)
        {
            Keys(spec, "do", "delay", "cases", "timeoutMs", "stableMs");
            Number(spec, "delay", 0, 60000);
        }
        _timeout = Number(spec, "timeoutMs", acting ? 0 : 5000, 60000);
        _stable = Number(spec, "stableMs", 0, _timeout);
        if (spec[acting ? "cases" : "any"] is not JsonArray { Count: >= 1 and <= 16 } list)
            throw new ArgumentException("expected 1..16 alternatives");
        Cases = new Case[list.Count];
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is not JsonObject entry) throw new ArgumentException($"invalid alternative {i}");
            JsonObject condition = entry;
            JsonObject? step = null;
            if (acting)
            {
                Keys(entry, "when", "step");
                condition = entry["when"] as JsonObject ?? throw new ArgumentException($"missing when at {i}");
                step = entry["step"] as JsonObject ?? throw new ArgumentException($"missing step at {i}");
                ValidateStep(step);
            }
            ValidateCondition(condition, 0);
            Cases[i] = new(condition, step);
        }
    }

    internal static void Keys(JsonObject obj, params string[] keys)
    {
        foreach (var pair in obj)
            if (!keys.Contains(pair.Key)) throw new ArgumentException($"unknown choice field '{pair.Key}'");
    }

    internal static int Number(JsonObject obj, string key, int fallback, int max)
    {
        if (!obj.ContainsKey(key)) return fallback;
        if (obj[key] is JsonValue v && v.TryGetValue<int>(out var n) && n >= 0 && n <= max) return n;
        throw new ArgumentException($"{key} must be 0..{max}");
    }

    internal static string Text(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)) return s;
        throw new ArgumentException("expected nonblank text");
    }

    private static void ValidateStep(JsonObject step)
    {
        var action = Text(step["do"]);
        string[] args = action switch
        {
            "noop" => [],
            "key" => ["chord"],
            "type" => ["text"],
            "hold" => ["key", "ms"],
            "click" or "scrollintoview" => ["element"],
            "setvalue" => ["element", "text"],
            _ => throw new ArgumentException($"unsupported choice action '{action}'")
        };
        Keys(step, ["do", "expect", "expectTimeoutMs", .. args]);
        foreach (string arg in args)
        {
            if (arg == "ms")
            {
                if (Number(step, arg, 0, 60000) == 0) throw new ArgumentException("hold needs positive ms");
            }
            else if (arg == "text" && step[arg] is JsonValue text && text.TryGetValue<string>(out _)) continue;
            else Text(step[arg]);
        }
        if (step.ContainsKey("expect"))
        {
            if (action == "noop" || step["expect"] is not JsonObject expect) throw new ArgumentException("invalid choice expect");
            ValidateCondition(expect, 0);
            Number(step, "expectTimeoutMs", 5000, 60000);
        }
        else if (step.ContainsKey("expectTimeoutMs")) throw new ArgumentException("expectTimeoutMs requires expect");
    }

    // The legacy evaluator ignores unknown or malformed keys. A branch must
    // reject those even inside negation or an otherwise unreachable arm.
    internal static void ValidateCondition(JsonObject cond, int depth)
    {
        if (depth > 8 || cond.Count == 0) throw new ArgumentException("empty or deeply nested choice condition");
        foreach (var (key, node) in cond)
        {
            switch (key)
            {
                case "not" when node is JsonObject child: ValidateCondition(child, depth+1); break;
                case "window": case "process": case "windowExists": case "windowGone":
                case "uiaText": case "text": Text(node); break;
                case "textLang" when cond.ContainsKey("text"): Text(node); break;
                case "pixel": case "regionDominant": case "textRect" when cond.ContainsKey("text"):
                    int coords = key == "pixel" ? 2 : 4;
                    int min = key == "textRect" ? 4 : coords+1;
                    int max = key == "regionDominant" ? 7 : 4;
                    if (node is not JsonArray a || a.Count < min || a.Count > max)
                        throw new ArgumentException($"invalid {key} shape");
                    for (int j = 0; j < coords; j++)
                        if (a[j] is not JsonValue v || !v.TryGetValue<int>(out var n) || (j >= 2 && n <= 0))
                            throw new ArgumentException($"invalid {key} coordinates");
                    if (key == "textRect") break;
                    var hex = Text(a[coords]).AsSpan();
                    if (hex.StartsWith("#")) hex = hex[1..];
                    if (hex.Length != 6 || !hex.ToString().All(Uri.IsHexDigit))
                        throw new ArgumentException("expected #RRGGBB");
                    if (a.Count > coords+1 && (a[coords+1] is not JsonValue tol ||
                        !tol.TryGetValue<int>(out int t) || t is < 0 or > 255))
                        throw new ArgumentException("invalid tolerance");
                    if (a.Count == 7 && (a[6] is not JsonValue frac || !frac.TryGetValue<double>(out double f)
                        || !double.IsFinite(f) || f <= 0 || f > 1)) throw new ArgumentException("invalid fraction");
                    break;
                default: throw new ArgumentException($"invalid choice condition '{key}'");
            }
        }
    }

    internal int FirstMatch(Func<JsonObject,bool> test)
    {
        for (int i = 0; i < Cases.Length; i++)
            if (test(Cases[i].When)) return i;
        return -1;
    }

    internal int Select(Func<int> poll, Func<long> elapsed, Action<int> sleep, int pollMs = 100)
    {
        int last = -1;
        long since = 0;
        while (true)
        {
            int found = poll();
            long now = elapsed();
            if (now > _timeout && _timeout != 0) return -1;
            if (found != last) { last = found; since = now; }
            if (found >= 0 && now - since >= _stable) return found;
            if (now >= _timeout) return -1;
            long delay = Math.Min(pollMs, _timeout-now);
            if (found >= 0) delay = Math.Min(delay, _stable-(now-since));
            sleep((int)delay);
        }
    }
}
