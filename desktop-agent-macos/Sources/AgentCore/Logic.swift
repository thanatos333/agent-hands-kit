import Foundation

/// Windows RelMove.cs (1.7.1): split one relative move into n parts.
public enum RelMove {
    public static let maxSteps = 1000
    public static let maxIntervalMs = 1000
    public static let maxTotalMs = 10000
    public static let defaultIntervalMs = 10

    /// The n parts of (dx, dy): they sum exactly to (dx, dy); a negative move mirrors the positive one.
    public static func split(_ dx: Int, _ dy: Int, _ steps: Int) -> [(dx: Int, dy: Int)] {
        precondition(steps >= 1, "steps must be at least 1")
        var parts: [(dx: Int, dy: Int)] = []
        parts.reserveCapacity(steps)
        var px: Int64 = 0, py: Int64 = 0
        for i in 1...steps {
            let tx = roundDiv(Int64(dx) * Int64(i), Int64(steps)), ty = roundDiv(Int64(dy) * Int64(i), Int64(steps))
            parts.append((Int(tx - px), Int(ty - py)))
            px = tx; py = ty
        }
        return parts
    }

    public static func validate(steps: Int, intervalMs: Int) -> String? {
        if steps < 1 || steps > maxSteps { return "--steps must be 1..\(maxSteps) (got \(steps))" }
        if intervalMs < 0 || intervalMs > maxIntervalMs { return "--interval-ms must be 0..\(maxIntervalMs) (got \(intervalMs))" }
        let total = Int64(steps - 1) * Int64(intervalMs)
        if total > Int64(maxTotalMs) { return "--steps x --interval-ms would take \(total) ms; at most \(maxTotalMs) ms per move" }
        return nil
    }

    /// Rounds half away from zero, so split(-dx) mirrors split(dx).
    static func roundDiv(_ a: Int64, _ b: Int64) -> Int64 {
        var q = abs(a) / b
        let r = abs(a) % b
        if 2 * r >= b { q += 1 }
        return a < 0 ? -q : q
    }
}

/// Windows MouseStream.cs (1.7.2).
public enum MouseStream {
    public static let defaultStep = 4
    public static let defaultIntervalMs = 8
    public static let defaultPreMs = 50
    public static let defaultPostMs = 50
    public static let maxStep = 10000
    public static let maxIntervalMs = 1000
    public static let maxHoldMs = 5000
    public static let maxEvents = 5000
    public static let maxTotalMs = 15000
    public static let buttons = ["none", "left", "right", "middle"]

    public static func eventCount(_ dx: Int, _ dy: Int, _ step: Int) -> Int64 {
        let m = max(abs(Int64(dx)), abs(Int64(dy)))
        return m == 0 ? 0 : (m + Int64(step) - 1) / Int64(step)
    }

    public static func plannedMs(_ dx: Int, _ dy: Int, _ step: Int, _ intervalMs: Int, _ button: String, _ preMs: Int, _ postMs: Int) -> Int64 {
        let n = eventCount(dx, dy, step)
        var ms: Int64 = n > 1 ? (n - 1) * Int64(intervalMs) : 0
        if button != "none" { ms += Int64(preMs + postMs) }
        return ms
    }

    public static func validate(_ dx: Int, _ dy: Int, _ step: Int, _ intervalMs: Int, _ button: String, _ preMs: Int, _ postMs: Int) -> String? {
        if !buttons.contains(button) { return "--button must be none|left|right|middle (got '\(button)')" }
        if step < 1 || step > maxStep { return "--step must be 1..\(maxStep) counts per event (got \(step))" }
        if intervalMs < 0 || intervalMs > maxIntervalMs { return "--interval-ms must be 0..\(maxIntervalMs) (got \(intervalMs))" }
        if preMs < 0 || preMs > maxHoldMs { return "--pre-ms must be 0..\(maxHoldMs) (got \(preMs))" }
        if postMs < 0 || postMs > maxHoldMs { return "--post-ms must be 0..\(maxHoldMs) (got \(postMs))" }
        let n = eventCount(dx, dy, step)
        if n > Int64(maxEvents) { return "dx/dy with --step \(step) need \(n) events; at most \(maxEvents) (raise --step)" }
        if n == 0 && button == "none" { return "nothing to do: dx and dy are 0 and no --button" }
        let total = plannedMs(dx, dy, step, intervalMs, button, preMs, postMs)
        if total > Int64(maxTotalMs) { return "the stream would take \(total) ms; at most \(maxTotalMs) ms (raise --step or lower --interval-ms)" }
        return nil
    }

    public static func plan(_ dx: Int, _ dy: Int, _ step: Int) -> [(dx: Int, dy: Int)] {
        let n = eventCount(dx, dy, step)
        return n == 0 ? [] : RelMove.split(dx, dy, Int(n))
    }
}

/// Windows InlineImage (1.7.1).
public enum InlineImage {
    public static let maxBytes = 8 * 1024 * 1024
    public static func mime(_ format: String) -> String { (format == "jpg" || format == "jpeg") ? "image/jpeg" : "image/png" }
    public static func add(to o: inout JObject, data: Data, format: String, prefix: String = "image") {
        o[prefix] = .string(data.base64EncodedString())
        o[prefix == "image" ? "mime" : prefix + "Mime"] = .string(mime(format))
        o[prefix + "Bytes"] = .int(data.count)
    }
}

/// How "step" waits between the actions and the capture (Windows SettleSpec).
public struct SettleSpec: Equatable {
    public static let none = "none", fixed = "fixed", stable = "stable"
    public static let defaultStableMs = 200, defaultTimeoutMs = 1000
    public var mode: String
    public var ms: Int
    public var stableMs: Int
    public var timeoutMs: Int
    public var rect: [Int]? = nil
    public var client: String? = nil
    public var window: String? = nil
}

/// What "step" captures at the end (Windows ShotSpec).
public struct ShotSpec: Equatable {
    public var rect: [Int]?
    public var client: String?
    public var window: String?
    public var format: String
    public var quality: Int
    public var scale: Double
    public var inline: Bool
    public var save: Bool
}

/// Windows StepSpec.Parse: the "shot" and "settle" options of a step request. Errors are BAD_ARGUMENT messages.
public enum StepSpec {
    public static func parse(_ req: JObject) -> (settle: SettleSpec?, shot: ShotSpec?, error: String?) {
        var rect: [Int]? = nil; var client: String? = nil; var window: String? = nil
        var format = "jpg", quality = 80, scale = 0.5, inline = true
        var save: Bool? = nil
        if let shotNode = req["shot"] {
            guard case .object(let so) = shotNode else { return (nil, nil, "shot must be an object, e.g. {\"client\":\"Notepad\",\"scale\":0.5}") }
            if let err = readRegion(so, "shot", &rect, &client, &window) { return (nil, nil, err) }
            if let f = so["format"] {
                var fs = str(f)?.lowercased() ?? ""
                if fs == "jpeg" { fs = "jpg" }
                if fs != "jpg" && fs != "png" { return (nil, nil, "shot.format must be \"jpg\" or \"png\"") }
                format = fs
            }
            if let q = so["quality"] {
                guard let qi = tryInt(q), qi >= 1, qi <= 100 else { return (nil, nil, "shot.quality must be an integer 1-100") }
                quality = qi
            }
            if let sc = so["scale"] {
                guard let s = tryDouble(sc), s > 0, s <= 1 else { return (nil, nil, "shot.scale must be a number in (0, 1]") }
                scale = s
            }
            if let inl = so["inline"] {
                guard let b = tryBool(inl) else { return (nil, nil, "shot.inline must be true or false") }
                inline = b
            }
            if let sv = so["save"] {
                guard let b = tryBool(sv) else { return (nil, nil, "shot.save must be true or false") }
                save = b
            }
        }
        let saveEff = save ?? !inline
        if !inline && !saveEff { return (nil, nil, "shot.inline and shot.save are both false: nothing would be returned") }
        let shot = ShotSpec(rect: rect, client: client, window: window, format: format, quality: quality, scale: scale, inline: inline, save: saveEff)

        let settle: SettleSpec
        let defaultStable = SettleSpec(mode: SettleSpec.stable, ms: 0, stableMs: SettleSpec.defaultStableMs, timeoutMs: SettleSpec.defaultTimeoutMs)
        switch req["settle"] {
        case nil:
            settle = defaultStable
        case .bool(let b)?:
            settle = b ? defaultStable : SettleSpec(mode: SettleSpec.none, ms: 0, stableMs: 0, timeoutMs: 0)
        case .object(let so2)?:
            if let msn = so2["ms"] {
                if so2.contains("stableMs") || so2.contains("timeoutMs") {
                    return (nil, nil, "settle: give either {\"ms\":n} (fixed wait) or {\"stableMs\",\"timeoutMs\"} (wait for a still image), not both")
                }
                guard let ms = tryInt(msn), ms >= 0, ms <= 10000 else { return (nil, nil, "settle.ms must be an integer 0-10000") }
                settle = SettleSpec(mode: SettleSpec.fixed, ms: ms, stableMs: 0, timeoutMs: 0)
            } else {
                var stableMs = SettleSpec.defaultStableMs, timeoutMs = SettleSpec.defaultTimeoutMs
                if let s1 = so2["stableMs"] {
                    guard let v = tryInt(s1), v >= 50, v <= 10000 else { return (nil, nil, "settle.stableMs must be an integer 50-10000") }
                    stableMs = v
                }
                if let t1 = so2["timeoutMs"] {
                    guard let v = tryInt(t1), v >= 100, v <= 30000 else { return (nil, nil, "settle.timeoutMs must be an integer 100-30000") }
                    timeoutMs = v
                }
                var r2: [Int]? = nil, c2: String? = nil, w2: String? = nil
                if let err = readRegion(so2, "settle", &r2, &c2, &w2) { return (nil, nil, err) }
                settle = SettleSpec(mode: SettleSpec.stable, ms: 0, stableMs: stableMs, timeoutMs: timeoutMs, rect: r2, client: c2, window: w2)
            }
        case let sn?:
            guard case .number = sn, let fixedMs = tryInt(sn) else {
                if case .string = sn, let fixedMs = tryInt(sn) {
                    if fixedMs < 0 || fixedMs > 10000 { return (nil, nil, "settle (fixed ms) must be 0-10000") }
                    return (SettleSpec(mode: SettleSpec.fixed, ms: fixedMs, stableMs: 0, timeoutMs: 0), shot, nil)
                }
                return (nil, nil, settleUsage)
            }
            if fixedMs < 0 || fixedMs > 10000 { return (nil, nil, "settle (fixed ms) must be 0-10000") }
            settle = SettleSpec(mode: SettleSpec.fixed, ms: fixedMs, stableMs: 0, timeoutMs: 0)
        }
        return (settle, shot, nil)
    }

    static let settleUsage = "settle must be false, a number of ms, {\"ms\":n} or {\"stableMs\":n,\"timeoutMs\":n[,\"rect\"|\"client\"|\"window\"]}"

    static func readRegion(_ o: JObject, _ what: String, _ rect: inout [Int]?, _ client: inout String?, _ window: inout String?) -> String? {
        rect = nil; client = str(o["client"]); window = str(o["window"])
        var n = 0
        if let rn = o["rect"] {
            n += 1
            guard let r = tryRect(rn) else { return "\(what).rect must be \"x,y,w,h\" or [x,y,w,h] with w,h > 0" }
            rect = r
        }
        if o.contains("client") { n += 1; if (client ?? "").isEmpty { return "\(what).client must be a window title or hwnd" } }
        if o.contains("window") { n += 1; if (window ?? "").isEmpty { return "\(what).window must be a window title or hwnd" } }
        if n > 1 { return "\(what): give only one of rect, client, window" }
        return nil
    }

    public static func tryRect(_ n: JSON) -> [Int]? {
        var v: [Int] = []
        if case .array(let a) = n {
            for e in a { guard let i = e.intValue else { return nil }; v.append(i) }
        } else {
            guard let s = str(n) else { return nil }
            for p in s.split(separator: ",", omittingEmptySubsequences: false) {
                guard let i = Int(p.trimmingCharacters(in: .whitespaces)) else { return nil }
                v.append(i)
            }
        }
        if v.count != 4 || v[2] <= 0 || v[3] <= 0 { return nil }
        return v
    }

    static func str(_ n: JSON?) -> String? {
        switch n {
        case .string(let s)?: return s
        case .number(let d)? where d == d.rounded(): return String(Int64(d))
        default: return nil
        }
    }

    static func tryInt(_ n: JSON) -> Int? {
        switch n {
        case .number: return n.intValue
        case .string(let s): return Int(s)
        default: return nil
        }
    }

    static func tryDouble(_ n: JSON) -> Double? {
        switch n {
        case .number(let d): return d
        case .string(let s): return Double(s)
        default: return nil
        }
    }

    static func tryBool(_ n: JSON) -> Bool? {
        switch n {
        case .bool(let b): return b
        case .string(let s):
            switch s.lowercased() { case "true": return true; case "false": return false; default: return nil }
        default: return nil
        }
    }
}
