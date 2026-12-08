using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DesktopMcp;

/// <summary>Guardrails and options. File: --config path, else DESKTOP_MCP_CONFIG,
/// else desktop-mcp.config.json beside the exe. Without a file the server is
/// READ-ONLY (observe / screenshot / wait_for only).</summary>
internal sealed class Config
{
    /// <summary>Processes whose windows may receive input (case-insensitive, without .exe).
    /// Input to any other foreground window is refused before anything is sent.</summary>
    public HashSet<string> AllowProcesses { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Clicks/typing whose target label matches one of these are refused
    /// (irreversible actions: send, delete, purchase, publish ...). The user does those.</summary>
    public List<Regex> DenyLabels { get; } = new();
    /// <summary>Key chords that are always refused (e.g. alt+f4 goes to whatever is in front).</summary>
    public HashSet<string> DenyKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>open_app names -> executable or app id.</summary>
    public Dictionary<string, string> Apps { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ReadOnly { get; private set; } = true;
    /// <summary>Return a fresh observe after every action (saves a round trip per step).</summary>
    public bool ObserveAfterAction { get; private set; } = true;
    public int MaxItems { get; private set; } = 60;
    public string Owner { get; private set; } = "desktop-mcp";
    public string? LogFile { get; private set; }
    public string Source { get; private set; } = "(none: read-only)";
    /// <summary>OCR language. "auto" (default): the user's language, plus a second en-US pass
    /// for Latin-looking lines when the en-US OCR pack is installed. Or a tag such as
    /// "en-US" / "ja" for one pass in that language.</summary>
    public string OcrLang { get; private set; } = "auto";

    public static readonly string[] DefaultDeny =
    {
        @"\b(send|submit|post|publish|delete|remove|purchase|buy|pay|order|checkout|transfer|unsubscribe|format|uninstall)\b",
        "送信|投稿|公開|削除|消去|購入|注文|支払|決済|振込|送金|退会|解約|初期化|アンインストール",
    };

    public static Config Load(string[] args)
    {
        var c = new Config();
        string? path = null;
        for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--config") path = args[i + 1];
        path ??= Environment.GetEnvironmentVariable("DESKTOP_MCP_CONFIG");
        if (path == null)
        {
            string beside = Path.Combine(AppContext.BaseDirectory, "desktop-mcp.config.json");
            if (File.Exists(beside)) path = beside;
        }
        foreach (var d in DefaultDeny) c.DenyLabels.Add(new Regex(d, RegexOptions.IgnoreCase));
        c.DenyKeys.Add("alt+f4");
        if (path == null) return c;
        var j = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new InvalidOperationException($"bad config {path}");
        c.Source = path;
        c.ReadOnly = j["readOnly"]?.GetValue<bool>() ?? false;
        c.ObserveAfterAction = j["observeAfterAction"]?.GetValue<bool>() ?? true;
        c.MaxItems = j["maxItems"]?.GetValue<int>() ?? 60;
        c.Owner = j["owner"]?.GetValue<string>() ?? "desktop-mcp";
        c.LogFile = j["logFile"]?.GetValue<string>();
        c.OcrLang = j["ocrLang"]?.GetValue<string>() ?? "auto";
        if (j["allowProcesses"] is JsonArray ap) foreach (var p in ap) c.AllowProcesses.Add(p!.GetValue<string>().Replace(".exe", "", StringComparison.OrdinalIgnoreCase));
        if (j["denyLabels"] is JsonArray dl) foreach (var p in dl) c.DenyLabels.Add(new Regex(p!.GetValue<string>(), RegexOptions.IgnoreCase));
        if (j["denyKeys"] is JsonArray dk) foreach (var p in dk) c.DenyKeys.Add(p!.GetValue<string>());
        if (j["apps"] is JsonObject apps) foreach (var kv in apps) c.Apps[kv.Key] = kv.Value!.GetValue<string>();
        if (Environment.GetEnvironmentVariable("DESKTOP_MCP_LOG") is { Length: > 0 } envLog) c.LogFile = envLog;
        if (c.AllowProcesses.Count == 0) c.ReadOnly = true;   // nothing allowed = read-only
        return c;
    }
}
