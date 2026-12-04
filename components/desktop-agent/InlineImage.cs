using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Inline (Base64) images in responses and the option parsing of the
/// "step" action (1.7.1). Pure logic, no desktop access, so it is unit-tested
/// in desktop-agent-tests.</summary>
public static class InlineImage
{
    /// <summary>Largest encoded image returned inline. Bigger images are saved
    /// to a file and the response carries the path plus a warning.</summary>
    public const int MaxBytes = 8 * 1024 * 1024;

    public static string Mime(string format) =>
        format is "jpg" or "jpeg" ? "image/jpeg" : "image/png";

    /// <summary>Adds image (Base64), mime and imageBytes to a response object.</summary>
    public static void AddTo(JsonObject o, byte[] data, string format, string prefix = "image")
    {
        o[prefix] = Convert.ToBase64String(data);
        o[prefix == "image" ? "mime" : prefix + "Mime"] = Mime(format);
        o[prefix + "Bytes"] = data.Length;
    }
}

/// <summary>How "step" waits between the actions and the capture.</summary>
public sealed record SettleSpec(string Mode, int Ms, int StableMs, int TimeoutMs, int[]? Rect, string? Client, string? Window)
{
    public const string None = "none", Fixed = "fixed", Stable = "stable";
    public const int DefaultStableMs = 200, DefaultTimeoutMs = 1000;
}

/// <summary>What "step" captures at the end.</summary>
public sealed record ShotSpec(int[]? Rect, string? Client, string? Window, string Format, int Quality, double Scale, bool Inline, bool Save);

public static class StepSpec
{
    /// <summary>Parses the "shot" and "settle" options of a step request.
    /// Returns an error message (BAD_ARGUMENT) instead of clamping silently.</summary>
    public static (SettleSpec? settle, ShotSpec? shot, string? error) Parse(JsonObject req)
    {
        // ---- shot
        int[]? rect = null; string? client = null, window = null;
        string format = "jpg"; int quality = 80; double scale = 0.5; bool inline = true; bool? save = null;
        if (req["shot"] is JsonNode shotNode)
        {
            if (shotNode is not JsonObject so) return (null, null, "shot must be an object, e.g. {\"client\":\"Notepad\",\"scale\":0.5}");
            var err = ReadRegion(so, "shot", out rect, out client, out window);
            if (err != null) return (null, null, err);
            if (so["format"] is JsonNode f)
            {
                string fs = Str(f)?.ToLowerInvariant() ?? "";
                if (fs is "jpeg") fs = "jpg";
                if (fs is not ("jpg" or "png")) return (null, null, "shot.format must be \"jpg\" or \"png\"");
                format = fs;
            }
            if (so["quality"] is JsonNode q)
            {
                if (!TryInt(q, out quality) || quality < 1 || quality > 100) return (null, null, "shot.quality must be an integer 1-100");
            }
            if (so["scale"] is JsonNode sc)
            {
                if (!TryDouble(sc, out scale) || !(scale > 0) || scale > 1) return (null, null, "shot.scale must be a number in (0, 1]");
            }
            if (so["inline"] is JsonNode inl)
            {
                if (!TryBool(inl, out inline)) return (null, null, "shot.inline must be true or false");
            }
            if (so["save"] is JsonNode sv)
            {
                if (!TryBool(sv, out bool s)) return (null, null, "shot.save must be true or false");
                save = s;
            }
        }
        bool saveEff = save ?? !inline;
        if (!inline && !saveEff) return (null, null, "shot.inline and shot.save are both false: nothing would be returned");
        var shot = new ShotSpec(rect, client, window, format, quality, scale, inline, saveEff);

        // ---- settle
        SettleSpec settle;
        var sn = req["settle"];
        if (sn == null)
            settle = new SettleSpec(SettleSpec.Stable, 0, SettleSpec.DefaultStableMs, SettleSpec.DefaultTimeoutMs, null, null, null);
        else if (sn is JsonValue sv2 && sv2.TryGetValue<bool>(out bool b))
        {
            if (b) settle = new SettleSpec(SettleSpec.Stable, 0, SettleSpec.DefaultStableMs, SettleSpec.DefaultTimeoutMs, null, null, null);
            else settle = new SettleSpec(SettleSpec.None, 0, 0, 0, null, null, null);
        }
        else if (sn is JsonValue && TryInt(sn, out int fixedMs))
        {
            if (fixedMs < 0 || fixedMs > 10000) return (null, null, "settle (fixed ms) must be 0-10000");
            settle = new SettleSpec(SettleSpec.Fixed, fixedMs, 0, 0, null, null, null);
        }
        else if (sn is JsonObject so2)
        {
            if (so2["ms"] is JsonNode msn)
            {
                if (so2.ContainsKey("stableMs") || so2.ContainsKey("timeoutMs"))
                    return (null, null, "settle: give either {\"ms\":n} (fixed wait) or {\"stableMs\",\"timeoutMs\"} (wait for a still image), not both");
                if (!TryInt(msn, out int ms) || ms < 0 || ms > 10000) return (null, null, "settle.ms must be an integer 0-10000");
                settle = new SettleSpec(SettleSpec.Fixed, ms, 0, 0, null, null, null);
            }
            else
            {
                int stableMs = SettleSpec.DefaultStableMs, timeoutMs = SettleSpec.DefaultTimeoutMs;
                if (so2["stableMs"] is JsonNode s1 && (!TryInt(s1, out stableMs) || stableMs < 50 || stableMs > 10000))
                    return (null, null, "settle.stableMs must be an integer 50-10000");
                if (so2["timeoutMs"] is JsonNode t1 && (!TryInt(t1, out timeoutMs) || timeoutMs < 100 || timeoutMs > 30000))
                    return (null, null, "settle.timeoutMs must be an integer 100-30000");
                var err = ReadRegion(so2, "settle", out var r2, out var c2, out var w2);
                if (err != null) return (null, null, err);
                settle = new SettleSpec(SettleSpec.Stable, 0, stableMs, timeoutMs, r2, c2, w2);
            }
        }
        else return (null, null, "settle must be false, a number of ms, {\"ms\":n} or {\"stableMs\":n,\"timeoutMs\":n[,\"rect\"|\"client\"|\"window\"]}");

        return (settle, shot, null);
    }

    private static string? ReadRegion(JsonObject o, string what, out int[]? rect, out string? client, out string? window)
    {
        rect = null; client = Str(o["client"]); window = Str(o["window"]);
        int n = 0;
        if (o["rect"] is JsonNode rn)
        {
            n++;
            if (!TryRect(rn, out rect)) return $"{what}.rect must be \"x,y,w,h\" or [x,y,w,h] with w,h > 0";
        }
        if (o.ContainsKey("client")) { n++; if (string.IsNullOrEmpty(client)) return $"{what}.client must be a window title or hwnd"; }
        if (o.ContainsKey("window")) { n++; if (string.IsNullOrEmpty(window)) return $"{what}.window must be a window title or hwnd"; }
        if (n > 1) return $"{what}: give only one of rect, client, window";
        return null;
    }

    public static bool TryRect(JsonNode n, out int[]? rect)
    {
        rect = null;
        int[] v;
        try
        {
            if (n is JsonArray a) v = a.Select(e => e!.GetValue<int>()).ToArray();
            else
            {
                string? s = Str(n);
                if (s == null) return false;
                v = s.Split(',').Select(p => int.Parse(p.Trim())).ToArray();
            }
        }
        catch { return false; }
        if (v.Length != 4 || v[2] <= 0 || v[3] <= 0) return false;
        rect = v; return true;
    }

    private static string? Str(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return s;
        if (v.TryGetValue<long>(out var l)) return l.ToString();
        return null;
    }

    private static bool TryInt(JsonNode n, out int i)
    {
        i = 0;
        if (n is not JsonValue v) return false;
        if (v.TryGetValue<int>(out i)) return true;
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d) && d >= int.MinValue && d <= int.MaxValue) { i = (int)d; return true; }
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, out i)) return true;
        return false;
    }

    private static bool TryDouble(JsonNode n, out double d)
    {
        d = 0;
        if (n is not JsonValue v) return false;
        if (v.TryGetValue<double>(out d)) return true;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return true;
        return false;
    }

    private static bool TryBool(JsonNode n, out bool b)
    {
        b = false;
        if (n is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out b)) return true;
        if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out b)) return true;
        return false;
    }
}
