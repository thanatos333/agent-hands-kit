using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace DesktopMcp;

/// <summary>Thin HTTP client for the resident desktop-agent server (same port/token
/// rules as desktop-agent.exe: DESKTOP_AGENT_PORT / DESKTOP_AGENT_DIR override).</summary>
internal sealed class Agent
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly string _url;
    private readonly string _owner;

    public Agent(string owner)
    {
        int port = int.TryParse(Environment.GetEnvironmentVariable("DESKTOP_AGENT_PORT"), out int p) && p is > 1024 and < 65536 ? p : 8791;
        string dir = Environment.GetEnvironmentVariable("DESKTOP_AGENT_DIR") is { Length: > 0 } d ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tools", "desktop-agent");
        string tokenPath = Path.Combine(dir, "token.txt");
        if (!File.Exists(tokenPath)) throw new InvalidOperationException($"desktop-agent token not found at {tokenPath}: is desktop-agent installed?");
        _http.DefaultRequestHeaders.Add("X-Token", File.ReadAllText(tokenPath).Trim());
        _url = $"http://127.0.0.1:{port}/cmd";
        _owner = owner;
    }

    /// <summary>Send one command. Returns data on ok:true; throws AgentFailure (with code/hint) otherwise.</summary>
    public JsonObject Call(JsonObject req)
    {
        req["owner"] ??= _owner;
        HttpResponseMessage resp;
        try
        {
            resp = _http.PostAsync(_url, new StringContent(req.ToJsonString(), Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            throw new AgentFailure("AGENT_UNREACHABLE", $"desktop-agent server is not reachable ({ex.Message})", "start it: Start-ScheduledTask AronaDesktopAgent");
        }
        string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        var node = JsonNode.Parse(body)?.AsObject() ?? throw new AgentFailure("BAD_RESPONSE", "empty response", null);
        if (node["ok"]?.GetValue<bool>() == true) return node["data"] as JsonObject ?? new JsonObject();
        throw new AgentFailure(node["code"]?.GetValue<string>() ?? "ERROR", node["error"]?.GetValue<string>() ?? "unknown error", node["hint"]?.GetValue<string>());
    }
}

internal sealed class AgentFailure : Exception
{
    public string Code { get; }
    public string? Hint { get; }
    public AgentFailure(string code, string message, string? hint) : base(message) { Code = code; Hint = hint; }
}
