import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
import AgentCore

// desktop-agent (macOS): `serve` runs the resident HTTP server (127.0.0.1:8791, X-Token);
// the other subcommands are a minimal client of a running server.

let usage = """
desktop-agent \(macAgentVersion) for macOS (protocol-compatible with the Windows desktop-agent \(protocolVersion))
usage:
  desktop-agent serve                   run the server (127.0.0.1:$DESKTOP_AGENT_PORT or 8791)
  desktop-agent status | ping | windows | monitors | lease-status | release-all | stop-server
  desktop-agent request '<json>'        send one raw request body, e.g. '{"action":"status"}'
  desktop-agent permissions [--prompt]  show (or ask for) Accessibility / Screen Recording
  desktop-agent version
  (--owner NAME before or after the command adds "owner" to the request)
env: DESKTOP_AGENT_PORT, DESKTOP_AGENT_DIR (default ~/tools/desktop-agent: token.txt, logs/, shots/, STOP)
"""

func printJSON(_ o: JObject) { print(o.json.serialized()) }

func clientRequest(_ body: String, config: AgentConfig) -> Int32 {
    guard let token = try? String(contentsOfFile: config.tokenPath, encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines) else {
        printJSON(JObject([("ok", .bool(false)), ("error", .string("no token at \(config.tokenPath); start the server first (desktop-agent serve)")),
                           ("code", .string("SERVER_UNREACHABLE"))]))
        return 1
    }
    var req = URLRequest(url: URL(string: "http://127.0.0.1:\(config.port)/")!)
    req.httpMethod = "POST"
    req.httpBody = Data(body.utf8)
    req.timeoutInterval = 180
    req.setValue("application/json", forHTTPHeaderField: "Content-Type")
    req.setValue(token, forHTTPHeaderField: "X-Token")
    let sem = DispatchSemaphore(value: 0)
    var out: Data? = nil
    var failure: String? = nil
    URLSession.shared.dataTask(with: req) { d, _, e in out = d; failure = e.map { $0.localizedDescription }; sem.signal() }.resume()
    sem.wait()
    if let f = failure {
        printJSON(JObject([("ok", .bool(false)), ("error", .string("server unreachable on 127.0.0.1:\(config.port): \(f)")), ("code", .string("SERVER_UNREACHABLE")),
                           ("next", .string("status; start the server (desktop-agent serve, usually a LaunchAgent); check DESKTOP_AGENT_PORT"))]))
        return 1
    }
    let text = String(decoding: out ?? Data(), as: UTF8.self)
    print(text)
    return (try? JSON.parse(text))?["ok"] == .bool(true) ? 0 : 1
}

var args = Array(CommandLine.arguments.dropFirst())
var owner: String? = nil
if let i = args.firstIndex(of: "--owner"), i + 1 < args.count { owner = args[i + 1]; args.removeSubrange(i...(i + 1)) }
let config = AgentConfig.fromEnvironment()
let cmd = args.first ?? "serve"

func withOwner(_ body: String) -> String {
    guard let o = owner, var obj = (try? JSON.parse(body))?.objectValue else { return body }
    if obj["owner"] == nil { obj["owner"] = .string(o) }
    return obj.json.serialized()
}

switch cmd {
case "serve":
    exit(runServer(config: config))
case "status", "ping", "windows", "stop-server", "monitors", "lease-status", "release-all":
    exit(clientRequest(withOwner("{\"action\":\"\(cmd)\"}"), config: config))
case "request":
    guard args.count >= 2 else { FileHandle.standardError.write(Data((usage + "\n").utf8)); exit(2) }
    exit(clientRequest(withOwner(args[1]), config: config))
case "permissions":
    printJSON(permissionsReport(prompt: args.contains("--prompt")))
    exit(0)
case "version", "--version", "-v":
    print("desktop-agent \(macAgentVersion) (macOS; protocol \(protocolVersion))")
    exit(0)
default:
    FileHandle.standardError.write(Data((usage + "\n").utf8))
    exit(cmd == "help" || cmd == "--help" || cmd == "-h" ? 0 : 2)
}
