using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopMcp;

/// <summary>MCP server over stdio (newline-delimited JSON-RPC 2.0). stdout carries the
/// protocol only; diagnostics go to the log file.</summary>
internal static class Program
{
    public const string Version = "0.1.0";

    private static int Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        Config cfg;
        Tools tools;
        try
        {
            cfg = Config.Load(args);
            tools = new Tools(cfg);
            Console.Error.WriteLine($"desktop-mcp {Version}: config {cfg.Source}; {Tools.OcrStatus(cfg)}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("desktop-mcp: " + ex.Message);
            return 1;
        }
        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        string? line;
        while ((line = stdin.ReadLine()) != null)
        {
            if (line.Trim().Length == 0) continue;
            JsonObject? msg;
            try { msg = JsonNode.Parse(line) as JsonObject; }
            catch { Write(stdout, Error(null, -32700, "parse error")); continue; }
            if (msg == null) continue;
            JsonNode? id = msg["id"]?.DeepClone();
            string method = msg["method"]?.GetValue<string>() ?? "";
            if (id == null) continue;   // notification (initialized, cancelled, ...): nothing to answer
            try
            {
                JsonNode result = method switch
                {
                    "initialize" => Initialize(msg["params"] as JsonObject, cfg),
                    "ping" => new JsonObject(),
                    "tools/list" => new JsonObject { ["tools"] = tools.List() },
                    "tools/call" => tools.Call(msg["params"] as JsonObject ?? new JsonObject()),
                    "resources/list" => new JsonObject { ["resources"] = new JsonArray() },
                    "prompts/list" => new JsonObject { ["prompts"] = new JsonArray() },
                    _ => throw new MethodNotFound(method),
                };
                Write(stdout, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
            }
            catch (MethodNotFound)
            {
                Write(stdout, Error(id, -32601, $"method not found: {method}"));
            }
            catch (Exception ex)
            {
                Write(stdout, Error(id, -32603, ex.Message));
            }
        }
        return 0;
    }

    private sealed class MethodNotFound(string m) : Exception(m);

    private static JsonObject Initialize(JsonObject? p, Config cfg)
    {
        string proto = p?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18";
        return new JsonObject
        {
            ["protocolVersion"] = proto,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject { ["name"] = "desktop-mcp", ["version"] = Version },
            ["instructions"] = Tools.Instructions(cfg),
        };
    }

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static readonly object WriteLock = new();
    private static void Write(StreamWriter w, JsonObject o)
    {
        lock (WriteLock) w.WriteLine(o.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
}
