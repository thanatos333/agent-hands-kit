import Foundation
#if canImport(Glibc)
import Glibc
#elseif canImport(Darwin)
import Darwin
#endif

public let protocolVersion = "1.7.2"          // the Windows desktop-agent version this server is compatible with
public let macAgentVersion = "0.1.0"          // this macOS implementation

/// Server configuration (Windows: Server.Port / BaseDir and friends).
public struct AgentConfig {
    public static let defaultPort = 8791
    public var port: Int
    public var baseDir: String
    public var tokenPath: String { (baseDir as NSString).appendingPathComponent("token.txt") }
    public var stopPath: String { (baseDir as NSString).appendingPathComponent("STOP") }
    public var shotsDir: String { (baseDir as NSString).appendingPathComponent("shots") }
    public var logDir: String { (baseDir as NSString).appendingPathComponent("logs") }

    public init(port: Int, baseDir: String) { self.port = port; self.baseDir = baseDir }

    /// DESKTOP_AGENT_PORT (1025..65535) and DESKTOP_AGENT_DIR, else 8791 and ~/tools/desktop-agent.
    public static func fromEnvironment(_ env: [String: String] = ProcessInfo.processInfo.environment) -> AgentConfig {
        var port = defaultPort
        if let p = env["DESKTOP_AGENT_PORT"].flatMap({ Int($0) }), p > 1024, p < 65536 { port = p }
        let dir: String
        if let d = env["DESKTOP_AGENT_DIR"], !d.isEmpty { dir = d }
        else { dir = (NSHomeDirectory() as NSString).appendingPathComponent("tools/desktop-agent") }
        return AgentConfig(port: port, baseDir: dir)
    }
}

/// The protocol layer: authentication, STOP file, lease, desktop gate, dispatch and the
/// response/error envelope. Everything platform-specific goes through `backend`.
public final class Agent {
    public let config: AgentConfig
    public let backend: DesktopBackend
    public private(set) var token = ""
    public let snapshots = SnapshotStore()
    /// Sleep in milliseconds; replaceable so tests run without real waits.
    public var sleepMs: (Double) -> Void = Agent.preciseWait
    /// Called by stop-server (after the response is written).
    public var onStop: (() -> Void)?

    let desktopGate = NSLock()
    let leaseLock = NSLock()
    var lease: (owner: String, expires: Date, explicit: Bool)?
    public static let autoLeaseTtl: TimeInterval = 20

    static let inputActions: Set<String> = [
        "click", "drag", "scroll", "move", "path", "key", "keydown", "keyup", "hold",
        "raw", "sequence", "step", "type", "setvalue", "scrollintoview", "paste", "focus", "launch",
        "pen-down", "pen-move", "pen-up", "pen-stroke", "close", "mouse-stream",
        "plan", "watch", "release-all",
    ]
    static let hwndBindActions: Set<String> = [
        "click", "drag", "scroll", "move", "path", "key", "keydown", "keyup", "hold",
        "raw", "sequence", "step", "type", "setvalue", "scrollintoview", "paste",
        "pen-down", "pen-move", "pen-up", "pen-stroke", "plan", "mouse-stream",
    ]
    static let metaActions: Set<String> = ["ping", "status", "idle", "stop-server"]

    public init(config: AgentConfig, backend: DesktopBackend) {
        self.config = config
        self.backend = backend
    }

    // MARK: token
    @discardableResult
    public func loadOrCreateToken() throws -> String {
        try FileManager.default.createDirectory(atPath: config.baseDir, withIntermediateDirectories: true)
        if let t = try? String(contentsOfFile: config.tokenPath, encoding: .utf8) {
            let tt = t.trimmingCharacters(in: .whitespacesAndNewlines)
            if tt.count >= 16 { token = tt; return tt }
        }
        var rng = SystemRandomNumberGenerator()
        let bytes = (0..<24).map { _ in UInt8.random(in: 0...255, using: &rng) }
        token = bytes.map { String(format: "%02x", $0) }.joined()
        try token.write(toFile: config.tokenPath, atomically: true, encoding: .utf8)
        chmod(config.tokenPath, 0o600)
        return token
    }

    // MARK: logging (one JSON line per action, logs/agent-YYYYMMDD.log)
    static func formatter(_ f: String) -> DateFormatter { let d = DateFormatter(); d.locale = Locale(identifier: "en_US_POSIX"); d.dateFormat = f; return d }
    static let tsFormat = formatter("yyyy-MM-dd'T'HH:mm:ss.SSS")
    static let dayFormat = formatter("yyyyMMdd")
    static let fileStamp = formatter("yyyyMMdd-HHmmss-SSS")
    let logLock = NSLock()

    public func log(_ action: String, _ detail: String, ok: Bool, error: String? = nil) {
        logLock.lock(); defer { logLock.unlock() }
        let now = Date()
        var rec = JObject([("ts", .string(Agent.tsFormat.string(from: now))), ("action", .string(action)),
                           ("detail", .string(detail)), ("ok", .bool(ok))])
        if let e = error { rec["error"] = .string(e) }
        let path = (config.logDir as NSString).appendingPathComponent("agent-\(Agent.dayFormat.string(from: now)).log")
        try? FileManager.default.createDirectory(atPath: config.logDir, withIntermediateDirectories: true)
        let line = Data((rec.json.serialized() + "\n").utf8)
        if let h = FileHandle(forWritingAtPath: path) {
            h.seekToEndOfFile(); h.write(line); h.closeFile()
        } else {
            try? line.write(to: URL(fileURLWithPath: path))
        }
    }

    static func summarize(_ req: JObject) -> String {
        var parts: [String] = []
        for (k, v) in req {
            if k == "action" || k == "text" { continue }
            var s = v.serialized()
            if s.count > 80 { s = String(s.prefix(80)) + "…" }
            parts.append("\(k)=\(s)")
        }
        if req.contains("text") { parts.append("text=<\(req["text"]?.stringValue?.count ?? 0) chars>") }
        return parts.joined(separator: " ")
    }

    // MARK: request handling
    /// Handles one HTTP request body. Returns the HTTP status and the JSON payload.
    public func handle(tokenHeader: String?, body: Data) -> (status: Int, payload: JObject) {
        var action = ""
        var reqForLog: JObject? = nil
        do {
            guard let t = tokenHeader, !token.isEmpty, t == token else {
                return (401, JObject([("ok", .bool(false)), ("error", .string("unauthorized: missing or bad token"))]))
            }
            let parsed: JSON
            do { parsed = try JSON.parse(data: body) }
            catch let e as JSONError { throw OpError("\(e)", type: "JsonReaderException") }
            var req: JObject
            switch parsed {
            case .object(let o): req = o
            case .null: req = JObject()
            default: throw OpError("The node must be of type 'JsonObject'.")
            }
            action = try Req.optString(req, "action") ?? ""
            reqForLog = req

            let readOnly = action == "ping" || action == "status" || action == "idle"
            if !readOnly && FileManager.default.fileExists(atPath: config.stopPath) {
                log(action, "", ok: false, error: "refused: STOP file present")
                return (200, JObject([("ok", .bool(false)), ("error", .string("agent is stopped (STOP file present). Remove the STOP file to resume."))]))
            }
            if !(Agent.metaActions.contains(action) || action == "lease-acquire" || action == "lease-release" || action == "lease-status") {
                try leaseGate(req, action)
                try hwndBindGate(req, action)
            }
            var data: JSON
            if Agent.metaActions.contains(action) {
                data = try dispatchMeta(action)
            } else {
                let start = Agent.monotonicMs()
                desktopGate.lock()
                defer { desktopGate.unlock() }
                data = try dispatchDesktop(action, &req)
                if case .object(var o) = data {
                    if !o.contains("elapsedMs") { o["elapsedMs"] = .int(Int(Agent.monotonicMs() - start)) }
                    let fg = backend.foreground()
                    o["fg"] = .obj([("process", .string(fg.process)), ("title", .string(fg.title)), ("hwnd", .int(fg.hwnd))])
                    data = .object(o)
                }
            }
            if action != "ping" && action != "status" { log(action, Agent.summarize(req), ok: true) }
            return (200, JObject([("ok", .bool(true)), ("data", data)]))
        } catch {
            let detail = reqForLog.map(Agent.summarize) ?? ""
            return (200, errorPayload(error, action: action, logDetail: detail))
        }
    }

    func errorPayload(_ error: Error, action: String, logDetail: String) -> JObject {
        var err = JObject([("ok", .bool(false))])
        if let ae = error as? AgentError {
            if !action.isEmpty { log(action, logDetail, ok: false, error: "\(ae.code): \(ae.message)") }
            err["error"] = .string("AgentError: " + ae.message)
            err["code"] = .string(ae.code)
            if let h = ae.hint { err["hint"] = .string(h) }
            if let d = ae.detail { err["detail"] = .object(d) }
            err["next"] = .string(ae.hint ?? ErrorCatalog.next[ae.code] ?? "capabilities --code " + ae.code)
            err["see"] = .string("capabilities --code " + ae.code)
        } else {
            let (type, msg) = Agent.describe(error)
            if !action.isEmpty { log(action, logDetail, ok: false, error: msg) }
            err["error"] = .string("\(type): \(msg)")
            err["next"] = .string(action.isEmpty ? "capabilities" : "capabilities --command \"\(action.replacingOccurrences(of: "-", with: " "))\"")
        }
        return err
    }

    static func describe(_ error: Error) -> (type: String, message: String) {
        switch error {
        case let e as OpError: return (e.typeName, e.message)
        case let e as AgentError: return ("AgentError", e.message)
        case let e as SequenceStepError: return ("SequenceStepError", e.message)
        default: return ("Exception", String(describing: error))
        }
    }

    // MARK: lease
    func callerOwner(_ req: JObject) throws -> String { try Req.optString(req, "owner") ?? "default" }

    func leaseGate(_ req: JObject, _ action: String) throws {
        guard Agent.inputActions.contains(action) else { return }
        let owner = try callerOwner(req)
        leaseLock.lock(); defer { leaseLock.unlock() }
        let now = Date()
        if let l = lease, l.expires > now, l.owner != owner {
            let left = Int(l.expires.timeIntervalSince(now))
            throw AgentError("DESKTOP_LEASED",
                "desktop is leased by '\(l.owner)' for \(left)s more; input '\(action)' from '\(owner)' refused (lease-acquire after it expires, or coordinate with the holder)",
                hint: "wait for the lease to expire (lease status), or pass the same --owner as the holder if it is you",
                detail: JObject([("holder", .string(l.owner)), ("secondsLeft", .int(left)), ("you", .string(owner))]))
        }
        // exactly the Windows rule: only a missing lease or one of ours is (re)placed by a 20 s auto lease;
        // our explicit lease is kept as-is; an expired lease of someone else is left alone (it blocks nobody)
        if lease == nil || lease!.owner == owner {
            if let l = lease, l.explicit, l.owner == owner { return }
            lease = (owner, now.addingTimeInterval(Agent.autoLeaseTtl), false)
        }
    }

    /// v1.6 helper: the holder of a live lease other than this owner.
    public func leaseHolder(otherThan owner: String) -> String? {
        leaseLock.lock(); defer { leaseLock.unlock() }
        if let l = lease, l.expires > Date(), l.owner != owner { return l.owner }
        return nil
    }

    func hwndBindGate(_ req: JObject, _ action: String) throws {
        guard Agent.hwndBindActions.contains(action), let hv = Req.present(req, "hwnd") else { return }
        let want = try Req.int64(hv, "hwnd")
        let fg = backend.foreground()
        if fg.hwnd != want {
            throw AgentError("WINDOW_NOT_FOREGROUND",
                "focus binding: foreground is hwnd \(fg.hwnd) (\(fg.process) \"\(fg.title)\"), not the bound hwnd \(want); input '\(action)' was NOT sent",
                hint: "run: focus \(want) --strict, then retry the same command (to close a window use: close \(want), which needs no focus)",
                detail: JObject([("bound", .int(want)), ("foreground", .obj([("hwnd", .int(fg.hwnd)), ("process", .string(fg.process)), ("title", .string(fg.title))]))]))
        }
    }

    // MARK: meta
    func dispatchMeta(_ action: String) throws -> JSON {
        switch action {
        case "ping": return .obj([("pong", .bool(true))])
        case "idle": return .obj([("idleSeconds", .num(Agent.round1(backend.idleSeconds())))])
        case "stop-server":
            log("stop-server", "shutdown requested via client", ok: true)
            let stop = onStop
            DispatchQueue.global().asyncAfter(deadline: .now() + 0.3) { stop?() }
            return .obj([("stopping", .bool(true))])
        case "status":
            let (locked, desk) = backend.lockState()
            let extras = backend.statusExtras()
            var o = JObject([
                ("serverVersion", .string(protocolVersion)),
                ("baseDir", .string(config.baseDir)), ("logDir", .string(config.logDir)), ("shotsDir", .string(config.shotsDir)),
                ("elevated", .bool(false)),
                ("pid", .int(Int(ProcessInfo.processInfo.processIdentifier))),
                ("sessionId", .int(Int(getsid(0)))),
                ("user", .string(NSUserName())),
                ("locked", .bool(locked)), ("inputDesktop", .string(desk)),
                ("idleSeconds", .num(Agent.round1(backend.idleSeconds()))),
                ("stopFilePresent", .bool(FileManager.default.fileExists(atPath: config.stopPath))),
                ("snapshotCacheHwnd", .int(snapshots.currentCacheHwnd)),
                ("workingSetMB", extras["workingSetMB"] ?? .num(0)),
                ("privateMemoryMB", extras["privateMemoryMB"] ?? .num(0)),
                ("startedWithToken", .bool(true)),
                ("platform", .string("macos")),
                ("agentVersion", .string(macAgentVersion)),
            ])
            for (k, v) in extras where k != "workingSetMB" && k != "privateMemoryMB" { o[k] = v }
            return .object(o)
        default:
            throw OpError("unknown action '\(action)'")
        }
    }

    // MARK: helpers
    static func round1(_ d: Double) -> Double { (d * 10).rounded() / 10 }
    static func round2(_ d: Double) -> Double { (d * 100).rounded() / 100 }

    /// Windows EnsureUnlocked: re-check over ~1.6 s before refusing.
    func ensureUnlocked(_ action: String) throws {
        var desk = ""
        for attempt in 0..<4 {
            let (locked, d) = backend.lockState()
            desk = d
            if !locked { return }
            if attempt < 3 { sleepMs(400) }
        }
        throw OpError("desktop is locked or on the secure desktop (input desktop = \(desk), confirmed over 4 checks spanning ~1.6s); refusing '\(action)'")
    }

    /// Hybrid wait: coarse sleep for the bulk, short sleeps for the last ~2 ms.
    public static func preciseWait(_ ms: Double) {
        if ms <= 0 { return }
        let target = monotonicMs() + ms
        if ms > 4 { usleep(useconds_t((ms - 2.5) * 1000)) }
        while monotonicMs() < target {
            if target - monotonicMs() > 1.5 { usleep(200) }
        }
    }

    public static func monotonicMs() -> Double { Double(DispatchTime.now().uptimeNanoseconds) / 1_000_000 }
}

/// Parameter access with the Windows (System.Text.Json GetValue<T>) semantics: a wrong JSON type is an
/// InvalidOperationException, a missing required key is "missing parameter 'k'", JSON null = absent.
public enum Req {
    static func present(_ req: JObject, _ key: String) -> JSON? {
        guard let v = req[key], !v.isNull else { return nil }
        return v
    }
    static func typeError(_ v: JSON, _ want: String) -> OpError {
        let kind: String
        switch v {
        case .string: kind = "String"
        case .number: kind = "Number"
        case .bool: kind = "Boolean"
        case .array: kind = "Array"
        case .object: kind = "Object"
        case .null: kind = "Null"
        }
        return OpError("An element of type '\(kind)' cannot be converted to a '\(want)'.")
    }
    public static func optString(_ req: JObject, _ key: String) throws -> String? {
        guard let v = present(req, key) else { return nil }
        guard let s = v.stringValue else { throw typeError(v, "System.String") }
        return s
    }
    public static func string(_ req: JObject, _ key: String) throws -> String {
        guard let s = try optString(req, key) else { throw OpError("missing parameter '\(key)'") }
        return s
    }
    public static func int(_ v: JSON, _ key: String) throws -> Int {
        guard let i = v.intValue else { throw typeError(v, "System.Int32") }
        return i
    }
    public static func int64(_ v: JSON, _ key: String) throws -> Int64 {
        guard let i = v.int64Value else { throw typeError(v, "System.Int64") }
        return i
    }
    public static func optInt(_ req: JObject, _ key: String, _ fallback: Int) throws -> Int {
        guard let v = present(req, key) else { return fallback }
        return try int(v, key)
    }
    public static func reqInt(_ req: JObject, _ key: String) throws -> Int {
        guard let v = present(req, key) else { throw OpError("missing parameter '\(key)'") }
        return try int(v, key)
    }
    public static func optBool(_ req: JObject, _ key: String, _ fallback: Bool) throws -> Bool {
        guard let v = present(req, key) else { return fallback }
        guard let b = v.boolValue else { throw typeError(v, "System.Boolean") }
        return b
    }
    public static func optDouble(_ req: JObject, _ key: String) throws -> Double? {
        guard let v = present(req, key) else { return nil }
        guard let d = v.doubleValue else { throw typeError(v, "System.Double") }
        return d
    }
    public static func optInt64(_ req: JObject, _ key: String) throws -> Int64? {
        guard let v = present(req, key) else { return nil }
        return try int64(v, key)
    }
    public static func intArray(_ v: JSON) throws -> [Int] {
        guard let a = v.arrayValue else { throw typeError(v, "System.Text.Json.Nodes.JsonArray") }
        return try a.map { try int($0, "") }
    }
}
