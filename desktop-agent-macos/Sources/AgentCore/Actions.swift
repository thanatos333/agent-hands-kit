import Foundation

/// Result of a capture (Windows DesktopOps.ShotResult). path "" = not saved.
public struct ShotResult {
    public var path: String
    public var elapsedMs: Int
    public var width: Int, height: Int
    public var format: String
    public var data: Data?
}

extension Agent {
    static let notOnMac: Set<String> = [
        "raw", "pen-down", "pen-move", "pen-up", "pen-stroke", "plan", "watch", "watch-status", "events",
        "find-image", "find-text",
        "detector-add", "detector-remove", "detector-list", "detector-show", "detector-status", "detector-verify",
        "detector-arm", "detector-review", "detector-record", "detector-recordings", "detector-suggest", "detector-label",
        "detector-report", "detector-export", "detector-import", "detector-sample", "detector-calibrate", "detector-probe",
    ]

    func notSupported(_ what: String) -> AgentError {
        AgentError("NOT_SUPPORTED_ON_MACOS", "'\(what)' is not implemented in the macOS desktop-agent \(macAgentVersion) (Windows-only for now)")
    }

    // MARK: windows / regions
    func resolveWindow(_ selector: String) throws -> WinInfo {
        let wins = backend.windows(includeCloaked: true)
        if let hv = Int64(selector) {
            if let w = wins.first(where: { $0.hwnd == hv }) { return w }
            throw AgentError("WINDOW_NOT_FOUND", "no visible window with hwnd \(hv)",
                             hint: "the window may be closed already; run `windows` and pick a current hwnd")
        }
        let matches = wins.filter { $0.title.range(of: selector, options: .caseInsensitive) != nil }
        if matches.isEmpty { throw AgentError("WINDOW_NOT_FOUND", "no window title matches '\(selector)'", hint: "run `windows` and use the numeric hwnd") }
        if matches.count > 1 {
            let names = matches.map { "[\($0.hwnd)] \($0.title)" }.joined(separator: "; ")
            throw AgentError("WINDOW_AMBIGUOUS", "window selector '\(selector)' is ambiguous: \(names)", hint: "use the numeric hwnd of the one you mean")
        }
        return matches[0]
    }

    /// Windows Anchor.Require: process name, title part or hwnd of a visible, non-minimized window -> its client rect.
    func anchorClient(_ selector: String) throws -> (x: Int, y: Int, w: Int, h: Int, hwnd: Int64) {
        let wins = backend.windows(includeCloaked: false).filter { !$0.minimized }
        let hit: WinInfo?
        if let hv = Int64(selector) { hit = wins.first { $0.hwnd == hv } }
        else {
            hit = wins.first { $0.processName.caseInsensitiveCompare(selector) == .orderedSame }
                ?? wins.first { $0.title.range(of: selector, options: .caseInsensitive) != nil }
        }
        guard let w = hit else {
            throw AgentError("ANCHOR_NOT_FOUND", "no visible, non-minimized window matches '\(selector)'",
                             hint: "windows; use the process name of the target; restore it if minimized")
        }
        let c = w.client ?? [w.x, w.y, w.width, w.height]
        return (c[0], c[1], c[2], c[3], w.hwnd)
    }

    func resolveRegion(_ req: JObject) throws -> (x: Int, y: Int, w: Int, h: Int, scope: String) {
        if let ra = Req.present(req, "rect") {
            let r = try Req.intArray(ra)
            guard r.count >= 4 else { throw OpError("Index was out of range. Must be non-negative and less than the size of the collection.", type: "ArgumentOutOfRangeException") }
            return (r[0], r[1], r[2], r[3], "rect")
        }
        if let csel = try Req.optString(req, "client") {
            let a = try anchorClient(csel)
            return (a.x, a.y, a.w, a.h, "client:\(a.hwnd)")
        }
        if let sel = try Req.optString(req, "window") {
            let w = try resolveWindow(sel)
            if w.minimized { throw OpError("window '\(w.title)' is minimized; focus it first") }
            return (w.x, w.y, w.width, w.height, "window:" + w.title)
        }
        let v = backend.virtualScreen()
        return (v.x, v.y, v.w, v.h, "full")
    }

    // MARK: capture helpers
    func captureScreenshot(_ x: Int, _ y: Int, _ w: Int, _ h: Int, out: String?, format: String = "png", quality: Int = 85,
                           scale: Double = 1.0, save: Bool = true, wantData: Bool = false, prefix: String = "shot") throws -> ShotResult {
        if w <= 0 || h <= 0 { throw OpError("invalid capture size \(w)x\(h)") }
        let t0 = Agent.monotonicMs()
        let jpg = format.lowercased() == "jpg" || format.lowercased() == "jpeg"
        let ext = jpg ? ".jpg" : ".png"
        var path = ""
        if save {
            try FileManager.default.createDirectory(atPath: config.shotsDir, withIntermediateDirectories: true)
            if let o = out {
                path = (o as NSString).pathExtension.isEmpty ? o + ext : o
                path = (path as NSString).expandingTildeInPath
                let dir = (path as NSString).deletingLastPathComponent
                if !dir.isEmpty { try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true) }
            } else {
                path = (config.shotsDir as NSString).appendingPathComponent("\(prefix)-\(Agent.fileStamp.string(from: Date()))\(ext)")
            }
        }
        let img = try backend.capture(x: x, y: y, w: w, h: h, scale: scale, format: jpg ? "jpg" : "png", quality: max(1, min(100, quality)))
        if save { try img.data.write(to: URL(fileURLWithPath: path)) }
        return ShotResult(path: path, elapsedMs: Int(Agent.monotonicMs() - t0), width: img.width, height: img.height,
                          format: jpg ? "jpg" : "png", data: (wantData || !save) ? img.data : nil)
    }

    /// Windows AttachImage: inline Base64 when asked and small enough, else the file path (+ warning).
    func attachImage(_ o: inout JObject, _ shot: ShotResult, inline: Bool) throws {
        if !shot.path.isEmpty { o["path"] = .string(shot.path) }
        var data = shot.data
        if data == nil, !shot.path.isEmpty, inline { data = try? Data(contentsOf: URL(fileURLWithPath: shot.path)) }
        if let d = data { o["bytes"] = .int(d.count) }
        else if !shot.path.isEmpty {
            let size = ((try? FileManager.default.attributesOfItem(atPath: shot.path))?[.size] as? NSNumber)?.intValue ?? 0
            o["bytes"] = .int(size)
        }
        guard inline, let d = data else { return }
        if d.count > InlineImage.maxBytes {
            if shot.path.isEmpty {
                try FileManager.default.createDirectory(atPath: config.shotsDir, withIntermediateDirectories: true)
                let p = (config.shotsDir as NSString).appendingPathComponent("shot-\(Agent.fileStamp.string(from: Date())).\(shot.format)")
                try d.write(to: URL(fileURLWithPath: p))
                o["path"] = .string(p)
            }
            o["warning"] = .string("image is \(d.count) bytes, over the inline limit of \(InlineImage.maxBytes); saved to 'path' instead (use a smaller scale or jpg)")
            return
        }
        InlineImage.add(to: &o, data: d, format: shot.format)
    }

    /// FNV-1a over the region's pixels (wait-stable).
    func regionHash(_ x: Int, _ y: Int, _ w: Int, _ h: Int) throws -> UInt64 {
        let img = try backend.captureRGBA(x: x, y: y, w: w, h: h)
        var hash: UInt64 = 14695981039346656037
        for b in img.pixels { hash ^= UInt64(b); hash = hash &* 1099511628211 }
        return hash
    }

    func waitStableCore(_ x: Int, _ y: Int, _ w: Int, _ h: Int, stableMs: Int, timeoutMs: Int) throws -> (stable: Bool, waitedMs: Int, changes: Int) {
        let t0 = Agent.monotonicMs()
        func el() -> Double { Agent.monotonicMs() - t0 }
        var last = try regionHash(x, y, w, h)
        var lastChange = 0.0
        var changes = 0
        while el() - lastChange < Double(stableMs) {
            if el() > Double(timeoutMs) { return (false, Int(el()), changes) }
            sleepMs(50)
            let h2 = try regionHash(x, y, w, h)
            if h2 != last { last = h2; lastChange = el(); changes += 1 }
        }
        return (true, Int(el()), changes)
    }

    func pixel(_ x: Int, _ y: Int) throws -> (Int, Int, Int) {
        let img = try backend.captureRGBA(x: x, y: y, w: 1, h: 1)
        return img.rgb(0, 0)
    }

    static func hex(_ c: (Int, Int, Int)) -> String { String(format: "#%02X%02X%02X", c.0, c.1, c.2) }
    static func parseHex(_ s: String) throws -> (Int, Int, Int) {
        let h = s.hasPrefix("#") ? String(s.dropFirst()) : s
        guard h.count == 6, let v = Int(h, radix: 16) else { throw OpError("bad color '\(s)' (use #RRGGBB)", type: "FormatException") }
        return ((v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF)
    }
    static func colorClose(_ a: (Int, Int, Int), _ b: (Int, Int, Int), _ tol: Int) -> Bool {
        abs(a.0 - b.0) <= tol && abs(a.1 - b.1) <= tol && abs(a.2 - b.2) <= tol
    }

    // MARK: input helpers (DesktopOps.ClickAt / Drag / MousePath / PressChord)
    static func buttonName(_ b: String) -> String {
        let l = b.lowercased()
        return l == "right" || l == "middle" ? l : "left"
    }

    func clickAt(_ x: Int, _ y: Int, button: String = "left", count: Int = 1) throws {
        let b = Agent.buttonName(button)
        try backend.moveMouse(x: x, y: y)
        sleepMs(40)
        if count < 1 { return }
        for i in 0..<count {
            try backend.mouseButton(b, down: true, clickState: i + 1)
            try backend.mouseButton(b, down: false, clickState: i + 1)
            if i + 1 < count { sleepMs(90) }
        }
    }

    func drag(_ x1: Int, _ y1: Int, _ x2: Int, _ y2: Int, button: String) throws {
        let b = Agent.buttonName(button)
        try backend.moveMouse(x: x1, y: y1)
        sleepMs(40)
        try backend.mouseButton(b, down: true, clickState: 1)
        do {
            let steps = 16
            for i in 1...steps {
                try backend.moveMouse(x: x1 + (x2 - x1) * i / steps, y: y1 + (y2 - y1) * i / steps)
                sleepMs(12)
            }
            sleepMs(40)
        } catch {
            try? backend.mouseButton(b, down: false, clickState: 1)
            throw error
        }
        try backend.mouseButton(b, down: false, clickState: 1)
    }

    func mousePath(_ pts: [(Int, Int)], durationMs: Int) throws {
        guard !pts.isEmpty else { return }
        let t0 = Agent.monotonicMs()
        let per = pts.count > 1 ? Double(durationMs) / Double(pts.count - 1) : 0
        for (i, p) in pts.enumerated() {
            let due = per * Double(i)
            let now = Agent.monotonicMs() - t0
            if due > now { sleepMs(due - now) }
            try backend.moveMouse(x: p.0, y: p.1)
        }
    }

    func pressChord(_ chord: String) throws {
        let keys = try KeyMap.parseChord(chord)
        var pressed: [KeyMap.Key] = []
        do {
            for k in keys { try backend.key(k, down: true); pressed.append(k) }
            while let k = pressed.last { try backend.key(k, down: false); pressed.removeLast() }
        } catch {
            for k in pressed.reversed() { try? backend.key(k, down: false) }
            throw error
        }
    }
}
