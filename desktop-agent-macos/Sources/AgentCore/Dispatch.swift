import Foundation

extension Agent {
    /// Windows Server.DispatchDesktop: every action except ping/status/idle/stop-server.
    func dispatchDesktop(_ action: String, _ req: inout JObject) throws -> JSON {
        if Agent.notOnMac.contains(action) { throw notSupported(action) }
        switch action {
        // ------------------------------------------------------------ lease
        case "lease-acquire":
            let owner = try callerOwner(req)
            let ttl = max(5, min(3600, try Req.optInt(req, "ttl", 300)))
            leaseLock.lock(); defer { leaseLock.unlock() }
            let now = Date()
            if let l = lease, l.expires > now, l.owner != owner, l.explicit {
                return .obj([("acquired", .bool(false)), ("heldBy", .string(l.owner)),
                             ("expiresInSec", .int(Int(l.expires.timeIntervalSince(now)))), ("explicit", .bool(l.explicit))])
            }
            lease = (owner, now.addingTimeInterval(TimeInterval(ttl)), true)
            return .obj([("acquired", .bool(true)), ("owner", .string(owner)), ("ttlSec", .int(ttl))])
        case "lease-release":
            let owner = try callerOwner(req)
            let force = try Req.optBool(req, "force", false)
            leaseLock.lock(); defer { leaseLock.unlock() }
            guard let l = lease else { return .obj([("released", .bool(false)), ("reason", .string("no lease held"))]) }
            if l.owner != owner && !force {
                return .obj([("released", .bool(false)), ("reason", .string("lease is held by '\(l.owner)'"))])
            }
            lease = nil
            return .obj([("released", .bool(true))])
        case "lease-status":
            leaseLock.lock(); defer { leaseLock.unlock() }
            let now = Date()
            guard let l = lease, l.expires > now else { return .obj([("held", .bool(false))]) }
            return .obj([("held", .bool(true)), ("owner", .string(l.owner)),
                         ("expiresInSec", .int(Int(l.expires.timeIntervalSince(now)))), ("explicit", .bool(l.explicit))])

        case "release-all":
            return .object(backend.releaseAll())

        // ------------------------------------------------------------ observe
        case "pixel":
            let x = try Req.reqInt(req, "x"), y = try Req.reqInt(req, "y")
            let c = try pixel(x, y)
            return .obj([("x", .int(x)), ("y", .int(y)), ("r", .int(c.0)), ("g", .int(c.1)), ("b", .int(c.2)), ("hex", .string(Agent.hex(c)))])
        case "histogram":
            let r = try resolveRegion(req)
            let top = max(1, min(32, try Req.optInt(req, "top", 8)))
            let img = try backend.captureRGBA(x: r.x, y: r.y, w: r.w, h: r.h)
            var counts: [Int: Int] = [:]
            var i = 0
            while i + 3 < img.pixels.count {
                let key = (Int(img.pixels[i]) << 16) | (Int(img.pixels[i + 1]) << 8) | Int(img.pixels[i + 2])
                counts[key, default: 0] += 1
                i += 4
            }
            let total = max(1, img.width * img.height)
            let sorted = counts.sorted { $0.value != $1.value ? $0.value > $1.value : $0.key < $1.key }.prefix(top)
            let arr: [JSON] = sorted.map { kv in
                .obj([("color", .string(Agent.hex(((kv.key >> 16) & 0xFF, (kv.key >> 8) & 0xFF, kv.key & 0xFF)))),
                      ("count", .int(kv.value)), ("frac", .num((Double(kv.value) / Double(total) * 10000).rounded() / 10000))])
            }
            return .obj([("x", .int(r.x)), ("y", .int(r.y)), ("width", .int(r.w)), ("height", .int(r.h)), ("colors", .array(arr))])
        case "monitors":
            return .obj([("monitors", .array(backend.monitors()))])
        case "wait-stable":
            let r = try resolveRegion(req)
            let stableMs = max(50, min(10000, try Req.optInt(req, "stableMs", 300)))
            let timeoutMs = max(100, min(30000, try Req.optInt(req, "timeoutMs", 5000)))
            let res = try waitStableCore(r.x, r.y, r.w, r.h, stableMs: stableMs, timeoutMs: timeoutMs)
            if !res.stable {
                throw AgentError("WAIT_TIMEOUT", "region \(r.x),\(r.y),\(r.w),\(r.h) kept changing for \(timeoutMs) ms (\(res.changes) changes)",
                    hint: "something is animating there (cursor caret, video, progress); pick a smaller region or a longer --timeout",
                    detail: JObject([("changes", .int(res.changes)), ("waitedMs", .int(res.waitedMs))]))
            }
            return .obj([("stable", .bool(true)), ("waitedMs", .int(res.waitedMs)), ("changes", .int(res.changes)),
                         ("x", .int(r.x)), ("y", .int(r.y)), ("width", .int(r.w)), ("height", .int(r.h))])
        case "wait-for":
            try ensureUnlocked(action)
            guard case .object(let cond)? = req["cond"], cond.count > 0 else {
                throw AgentError("BAD_ARGUMENT", "wait-for needs a condition",
                    hint: "e.g. wait-for --window-exists \"名前を付けて保存\" or --text \"保存しました\" or --cond '{\"pixel\":[x,y,\"#RRGGBB\"]}'")
            }
            for k in cond.keys where !Agent.conditionKeys.contains(k) {
                throw AgentError("BAD_ARGUMENT", "unknown condition key '\(k)'", hint: "keys: " + Agent.conditionKeys.joined(separator: ", "))
            }
            let timeoutMs = max(100, min(60000, try Req.optInt(req, "timeoutMs", 5000)))
            let t0 = Agent.monotonicMs()
            var obs = ""
            if try waitForCondition(cond, timeoutMs, &obs) {
                return .obj([("met", .bool(true)), ("waitedMs", .int(Int(Agent.monotonicMs() - t0))), ("observed", .string(obs.trimmingCharacters(in: .whitespaces)))])
            }
            var detail = JObject([("waitedMs", .int(Int(Agent.monotonicMs() - t0))), ("observed", .string(obs.trimmingCharacters(in: .whitespaces)))])
            if try Req.optBool(req, "failShot", true), let fp = failShot(condRect(cond)) { detail["failShot"] = .string(fp) }
            throw AgentError("WAIT_TIMEOUT", "condition not met within \(timeoutMs) ms: \(cond.json.serialized())",
                             hint: "look at 'observed' first; open failShot only if that is not enough", detail: detail)
        case "look":
            return try look(req)
        case "windows":
            let fp = try Req.optString(req, "process"), ft = try Req.optString(req, "title")
            var arr: [JSON] = []
            for w in backend.windows(includeCloaked: true) {
                if let p = fp, w.processName.caseInsensitiveCompare(p) != .orderedSame { continue }
                if let t = ft, w.title.range(of: t, options: .caseInsensitive) == nil { continue }
                arr.append(Agent.winJSON(w))
            }
            return .obj([("windows", .array(arr))])
        case "screenshot":
            try ensureUnlocked(action)
            let r = try resolveRegion(req)
            let inline = try Req.optBool(req, "inline", false)
            let save = try Req.optBool(req, "save", !inline)
            if !inline && !save { throw AgentError("BAD_ARGUMENT", "inline=false and save=false: nothing would be returned", hint: "drop save=false, or add inline=true") }
            let format = try Req.optString(req, "format") ?? "png"
            let quality = try Req.optInt(req, "quality", 85)
            let scale = try Req.optDouble(req, "scale") ?? 1.0
            if scale <= 0 || scale > 1 { throw OpError("scale must be in (0, 1]") }
            if try Req.optBool(req, "changed", false) { throw notSupported("screenshot --changed") }
            let shot = try captureScreenshot(r.x, r.y, r.w, r.h, out: try Req.optString(req, "out"), format: format, quality: quality,
                                             scale: scale, save: save, wantData: inline)
            var o = JObject([("scope", .string(r.scope)), ("x", .int(r.x)), ("y", .int(r.y)), ("srcWidth", .int(r.w)), ("srcHeight", .int(r.h)),
                             ("width", .int(shot.width)), ("height", .int(shot.height)), ("format", .string(shot.format)), ("captureMs", .int(shot.elapsedMs))])
            try attachImage(&o, shot, inline: inline)
            return .object(o)
        case "snapshot":
            // Delta snapshots are Windows-only. Refuse their options explicitly: a plain snapshot
            // returned for them would read as a completed (waited) delta to a caller that checks ok.
            for key in ["deltaSession", "since", "waitChangeMs", "resetDelta"] where Req.present(req, key) != nil {
                throw notSupported("snapshot \(key)")
            }
            try ensureUnlocked(action)
            let hwnd: Int64
            if let sel = try Req.optString(req, "window") { hwnd = try resolveWindow(sel).hwnd }
            else {
                hwnd = backend.foreground().hwnd
                if hwnd == 0 { throw OpError("no foreground window") }
            }
            let depth = try Req.optInt(req, "depth", 10)
            let maxEl = try Req.optInt(req, "max", 300)
            var region: [Int]? = nil
            if let rv = Req.present(req, "region") {
                let r = try Req.intArray(rv)
                if r.count != 4 { throw OpError("region must be [x,y,w,h]") }
                region = r
            }
            let tree = try backend.uiTree(hwnd: hwnd, maxDepth: depth, rawLimit: 1500)
            return .object(snapshots.build(tree: tree, hwnd: hwnd, maxElements: maxEl, region: region, diff: try Req.optBool(req, "diff", false)))
        case "focus":
            try ensureUnlocked(action)
            let w = try resolveWindow(try Req.string(req, "window"))
            var ok = backend.focus(hwnd: w.hwnd)
            if !ok { sleepMs(150); ok = backend.focus(hwnd: w.hwnd) }
            let fg = backend.foreground()
            if !ok, try Req.optBool(req, "strict", false) {
                throw AgentError("FOCUS_FAILED",
                    "window \(w.hwnd) (\"\(w.title)\") could not be brought to the front; foreground is \(fg.hwnd) (\(fg.process) \"\(fg.title)\")",
                    hint: "macOS refused the foreground change (another app holds focus, a sheet/dialog is up, or Accessibility is not granted); look at a screenshot, then retry. Do not send input meanwhile.",
                    detail: JObject([("target", .int(w.hwnd)), ("foreground", .obj([("hwnd", .int(fg.hwnd)), ("process", .string(fg.process)), ("title", .string(fg.title))]))]))
            }
            return .obj([("hwnd", .int(w.hwnd)), ("title", .string(w.title)), ("process", .string(w.processName)), ("foregroundNow", .bool(ok))])
        case "close":
            return try closeAction(req)

        // ------------------------------------------------------------ mouse
        case "click":
            try ensureUnlocked(action)
            let button = try Req.optString(req, "button") ?? "left"
            let count = try Req.optInt(req, "count", 1)
            if let eid = try Req.optString(req, "element") {
                let r = try backend.clickElement(try snapshots.element(eid), button: button, count: count)
                return .obj([("element", .string(eid)), ("how", .string(r.how)), ("name", .string(r.name)), ("type", .string(r.type))])
            }
            if let anchorSel = try Req.optString(req, "anchorWindow"), Req.present(req, "relX") != nil, Req.present(req, "relY") != nil {
                let w = try resolveWindow(anchorSel)
                let relX = try Req.reqInt(req, "relX"), relY = try Req.reqInt(req, "relY")
                let ax = relX >= 0 ? w.x + relX : w.x + w.width + relX
                let ay = relY >= 0 ? w.y + relY : w.y + w.height + relY
                try clickAt(ax, ay, button: button, count: count)
                return .obj([("how", .string("anchor-relative")), ("x", .int(ax)), ("y", .int(ay)), ("anchor", .string(w.title)), ("button", .string(button)), ("count", .int(count))])
            }
            if Req.present(req, "ix") != nil {
                let iw = try Req.reqInt(req, "imgW"), ih = try Req.reqInt(req, "imgH")
                guard let ix = try Req.optDouble(req, "ix") else { throw OpError("missing parameter 'ix'") }
                guard let iy = try Req.optDouble(req, "iy") else { throw OpError("missing parameter 'iy'") }
                let v = backend.virtualScreen()
                let rx = v.x + Int((ix * Double(v.w) / Double(iw)).rounded(.toNearestOrEven))
                let ry = v.y + Int((iy * Double(v.h) / Double(ih)).rounded(.toNearestOrEven))
                try clickAt(rx, ry, button: button, count: count)
                return .obj([("how", .string("image-coordinate")), ("x", .int(rx)), ("y", .int(ry)), ("button", .string(button)), ("count", .int(count))])
            }
            guard let xv = Req.present(req, "x"), let yv = Req.present(req, "y") else { throw OpError("click needs 'element' or 'x'+'y'") }
            let x = try Req.int(xv, "x"), y = try Req.int(yv, "y")
            try clickAt(x, y, button: button, count: count)
            return .obj([("how", .string("coordinate")), ("x", .int(x)), ("y", .int(y)), ("button", .string(button)), ("count", .int(count))])
        case "drag":
            try ensureUnlocked(action)
            try drag(try Req.reqInt(req, "x1"), try Req.reqInt(req, "y1"), try Req.reqInt(req, "x2"), try Req.reqInt(req, "y2"),
                     button: try Req.optString(req, "button") ?? "left")
            return .obj([("dragged", .bool(true))])
        case "scroll":
            try ensureUnlocked(action)
            let x = try Req.reqInt(req, "x"), y = try Req.reqInt(req, "y")
            let delta = try Req.optInt(req, "delta", -360), horizontal = try Req.optBool(req, "horizontal", false)
            try backend.moveMouse(x: x, y: y)
            sleepMs(30)
            try backend.scroll(x: x, y: y, delta: delta, horizontal: horizontal)
            return .obj([("scrolled", .bool(true))])
        case "move":
            let relative = try Req.optBool(req, "relative", false)
            if !relative && (Req.present(req, "steps") != nil || Req.present(req, "intervalMs") != nil) {
                throw AgentError("BAD_ARGUMENT", "--steps/--interval-ms need --rel (for a smooth absolute move use path)", hint: "capabilities --command move")
            }
            let steps = try Req.optInt(req, "steps", 1), intervalMs = try Req.optInt(req, "intervalMs", RelMove.defaultIntervalMs)
            if relative, let bad = RelMove.validate(steps: steps, intervalMs: intervalMs) { throw AgentError("BAD_ARGUMENT", bad, hint: "capabilities --command move") }
            try ensureUnlocked(action)
            if relative {
                let dx = try Req.reqInt(req, "x"), dy = try Req.reqInt(req, "y")
                if steps == 1 { try backend.moveRelative(dx: dx, dy: dy); return .obj([("moved", .string("relative"))]) }
                let parts = RelMove.split(dx, dy, steps)
                let t0 = Agent.monotonicMs()
                for (i, p) in parts.enumerated() {
                    let due = Double(i * intervalMs)
                    let now = Agent.monotonicMs() - t0
                    if due > now { sleepMs(due - now) }
                    if p.dx != 0 || p.dy != 0 { try backend.moveRelative(dx: p.dx, dy: p.dy) }
                }
                return .obj([("moved", .string("relative")), ("dx", .int(dx)), ("dy", .int(dy)), ("steps", .int(steps)), ("intervalMs", .int(intervalMs)),
                             ("durationMs", .num(Agent.round1(Agent.monotonicMs() - t0)))])
            }
            try backend.moveMouse(x: try Req.reqInt(req, "x"), y: try Req.reqInt(req, "y"))
            return .obj([("moved", .bool(true))])
        case "mouse-stream":
            return try mouseStream(req)
        case "path":
            try ensureUnlocked(action)
            guard case .array(let pts)? = req["points"], !pts.isEmpty else { throw OpError("path needs 'points': [[x,y],...]") }
            var list: [(Int, Int)] = []
            var pressure = false
            for p in pts {
                guard case .array(let a) = p, a.count >= 2 else { throw OpError("path point must be [x,y] or [x,y,pressure]") }
                if a.count >= 3 { pressure = true }
                list.append((try Req.int(a[0], "x"), try Req.int(a[1], "y")))
            }
            if pressure || Req.present(req, "pressureProfile") != nil || Req.present(req, "pressure") != nil { throw notSupported("path with pen pressure") }
            let duration = try Req.optInt(req, "duration", 500)
            let t0 = Agent.monotonicMs()
            try mousePath(list, durationMs: duration)
            return .obj([("points", .int(list.count)), ("durationMs", .int(duration)), ("actualMs", .int(Int(Agent.monotonicMs() - t0)))])

        // ------------------------------------------------------------ keyboard
        case "keydown":
            try ensureUnlocked(action)
            let k = try Req.string(req, "key")
            try backend.key(try KeyMap.resolveToken(k), down: true)
            return .obj([("down", .string(k))])
        case "keyup":
            try ensureUnlocked(action)
            let k = try Req.string(req, "key")
            try backend.key(try KeyMap.resolveToken(k), down: false)
            return .obj([("up", .string(k))])
        case "hold":
            try ensureUnlocked(action)
            let ms = try Req.optInt(req, "ms", 0)
            if ms <= 0 || ms > 60000 { throw OpError("hold 'ms' must be 1..60000") }
            let k = try Req.string(req, "key")
            let key = try KeyMap.resolveToken(k)
            let t0 = Agent.monotonicMs()
            try backend.key(key, down: true)
            sleepMs(Double(ms))
            try backend.key(key, down: false)
            let actual = Int(Agent.monotonicMs() - t0)
            return .obj([("held", .string(k)), ("requestedMs", .int(ms)), ("actualMs", .int(actual)), ("errorMs", .int(actual - ms))])
        case "key":
            try ensureUnlocked(action)
            let chord = try Req.string(req, "chord")
            try pressChord(chord)
            return .obj([("pressed", .string(chord))])
        case "type":
            try ensureUnlocked(action)
            let text = try Req.string(req, "text")
            try backend.typeText(text)
            return .obj([("typedChars", .int(text.utf16.count))])
        case "setvalue":
            try ensureUnlocked(action)
            let eid = try Req.string(req, "element"), text = try Req.string(req, "text")
            let how = try backend.setElementValue(try snapshots.element(eid), text: text)
            return .obj([("element", .string(eid)), ("how", .string(how)), ("value", .string(text))])
        case "scrollintoview":
            try ensureUnlocked(action)
            let eid = try Req.string(req, "element")
            try backend.scrollElementIntoView(try snapshots.element(eid))
            return .obj([("element", .string(eid)), ("how", .string("scroll-item"))])
        case "launch":
            try ensureUnlocked(action)
            let app = try Req.string(req, "app")
            let pid = try backend.launch(app: app, args: try Req.optString(req, "args"))
            return .obj([("pid", .int(pid)), ("app", .string(app))])
        case "clipboard-get":
            try ensureUnlocked(action)
            return .obj([("text", .string(backend.clipboardGet() ?? ""))])
        case "clipboard-set":
            try ensureUnlocked(action)
            let text = try Req.string(req, "text")
            if !backend.clipboardSet(text) { throw OpError("the clipboard could not be written") }
            log("clipboard-set", "<\(text.utf16.count) chars>", ok: true)
            return .obj([("set", .bool(true)), ("chars", .int(text.utf16.count))])
        case "paste":
            return try paste(req)

        // ------------------------------------------------------------ batches
        case "sequence":
            try ensureUnlocked(action)
            guard case .array(let steps)? = req["steps"] else { throw OpError("sequence needs 'steps' array") }
            let dryRun = try Req.optBool(req, "dryRun", false)
            let guardHwnd = try Req.optInt64(req, "guardHwnd") ?? Req.optInt64(req, "hwnd") ?? 0
            let receipt = try Req.optBool(req, "receipt", true)
            let seq = try runSequence(steps, dryRun: dryRun, guardHwnd: guardHwnd, wantReceipt: receipt, inline: try Req.optBool(req, "inline", false))
            if try Req.optBool(req, "quiet", false), seq["error"] == nil {
                return .obj([("ok", .bool(true)), ("executed", seq["executed"] ?? .int(0)), ("totalMs", seq["totalMs"] ?? .int(0))])
            }
            return .object(seq)
        case "step":
            return try stepAction(req)
        default:
            throw OpError("unknown action '\(action)'")
        }
    }

    func mouseStream(_ req: JObject) throws -> JSON {
        let dx = try Req.optInt(req, "dx", 0), dy = try Req.optInt(req, "dy", 0)
        let step = try Req.optInt(req, "step", MouseStream.defaultStep)
        let intervalMs = try Req.optInt(req, "intervalMs", MouseStream.defaultIntervalMs)
        let button = (try Req.optString(req, "button") ?? "none").trimmingCharacters(in: .whitespaces).lowercased()
        let preMs = try Req.optInt(req, "preMs", MouseStream.defaultPreMs), postMs = try Req.optInt(req, "postMs", MouseStream.defaultPostMs)
        let noCoalesce = try Req.optBool(req, "noCoalesce", false)
        if let bad = MouseStream.validate(dx, dy, step, intervalMs, button, preMs, postMs) {
            throw AgentError("BAD_ARGUMENT", bad, hint: "capabilities --command mouse-stream")
        }
        try ensureUnlocked("mouse-stream")
        let parts = MouseStream.plan(dx, dy, step)
        let tStart = Agent.monotonicMs()
        var pressed = false
        var sent = 0, sumX = 0, sumY = 0
        var motionMs = 0.0
        defer { if pressed { try? backend.mouseButton(button, down: false, clickState: 1) } }   // never leave it held
        if button != "none" {
            try backend.mouseButton(button, down: true, clickState: 1)
            pressed = true
            if preMs > 0 { sleepMs(Double(preMs)) }
        }
        let t0 = Agent.monotonicMs()
        for (i, p) in parts.enumerated() {
            let due = Double(i * intervalMs)
            let now = Agent.monotonicMs() - t0
            if due > now { sleepMs(due - now) }
            if p.dx == 0 && p.dy == 0 { continue }
            try backend.moveRelative(dx: p.dx, dy: p.dy)
            sent += 1; sumX += p.dx; sumY += p.dy
        }
        motionMs = Agent.monotonicMs() - t0
        if pressed && postMs > 0 { sleepMs(Double(postMs)) }
        if pressed { pressed = false; try backend.mouseButton(button, down: false, clickState: 1) }
        return .obj([("streamed", .bool(true)), ("dx", .int(sumX)), ("dy", .int(sumY)), ("events", .int(sent)), ("step", .int(step)),
                     ("intervalMs", .int(intervalMs)), ("button", .string(button)),
                     ("preMs", .int(button == "none" ? 0 : preMs)), ("postMs", .int(button == "none" ? 0 : postMs)),
                     ("noCoalesce", .bool(noCoalesce)),
                     ("motionMs", .num(Agent.round1(motionMs))), ("durationMs", .num(Agent.round1(Agent.monotonicMs() - tStart)))])
    }

    func closeAction(_ req: JObject) throws -> JSON {
        try ensureUnlocked("close")
        let w = try resolveWindow(try Req.string(req, "window"))
        if let ep = try Req.optString(req, "expectProcess"), w.processName.caseInsensitiveCompare(ep) != .orderedSame {
            throw AgentError("WINDOW_MISMATCH", "window \(w.hwnd) belongs to '\(w.processName)', not '\(ep)'; nothing was closed",
                             hint: "list windows again and pick the right hwnd", detail: Agent.winBrief(w))
        }
        if let et = try Req.optString(req, "expectTitle"), w.title.range(of: et, options: .caseInsensitive) == nil {
            throw AgentError("WINDOW_MISMATCH", "window \(w.hwnd) title \"\(w.title)\" does not contain \"\(et)\"; nothing was closed",
                             hint: "list windows again and pick the right hwnd", detail: Agent.winBrief(w))
        }
        let timeoutMs = try Req.optInt(req, "timeoutMs", 5000)
        let t0 = Agent.monotonicMs()
        if try !backend.closeWindow(hwnd: w.hwnd) {
            throw AgentError("CLOSE_FAILED", "window \(w.hwnd) has no close button the Accessibility API can press", detail: Agent.winBrief(w))
        }
        func alive() -> Bool { backend.windows(includeCloaked: true).contains { $0.hwnd == w.hwnd && !$0.minimized } }
        while Agent.monotonicMs() - t0 < Double(timeoutMs) && alive() { sleepMs(100) }
        var res = Agent.winBrief(w)
        if !alive() { res["closed"] = .bool(true); res["waitedMs"] = .int(Int(Agent.monotonicMs() - t0)); return .object(res) }
        let dialogs = backend.windows(includeCloaked: false).filter { $0.hwnd != w.hwnd && $0.pid == w.pid }.map { JSON.object(Agent.winBrief($0)) }
        res["closed"] = .bool(false); res["waitedMs"] = .int(Int(Agent.monotonicMs() - t0)); res["dialogs"] = .array(dialogs)
        throw AgentError("CLOSE_BLOCKED",
            "window \(w.hwnd) is still open after \(timeoutMs) ms" + (dialogs.isEmpty ? "" : "; \(dialogs.count) dialog(s) of the app are open (e.g. \"save changes?\")"),
            hint: "snapshot the dialog and choose its button explicitly (Save / Don't save / Cancel) -- never discard work without the user's say; then run close again",
            detail: res)
    }

    static func winJSON(_ w: WinInfo) -> JSON {
        .obj([("hwnd", .int(w.hwnd)), ("title", .string(w.title)), ("className", .string(w.className)),
              ("pid", .int(w.pid)), ("process", .string(w.processName)),
              ("x", .int(w.x)), ("y", .int(w.y)), ("width", .int(w.width)), ("height", .int(w.height)),
              ("minimized", .bool(w.minimized)), ("foreground", .bool(w.foreground)), ("cloaked", .bool(w.cloaked)),
              ("client", w.client.map { .ints($0) } ?? .null)])
    }

    static func winBrief(_ w: WinInfo) -> JObject {
        JObject([("hwnd", .int(w.hwnd)), ("title", .string(w.title)), ("process", .string(w.processName)), ("pid", .int(w.pid)), ("className", .string(w.className))])
    }

    /// Windows "look" (v1.5) without OCR: what is in front, what else is open, the named controls.
    func look(_ req: JObject) throws -> JSON {
        try ensureUnlocked("look")
        let fg = backend.foreground()
        var data = JObject()
        var fgo = JObject([("hwnd", .int(fg.hwnd)), ("process", .string(fg.process)), ("title", .string(fg.title))])
        if let r = backend.foregroundRect() { fgo["r"] = .ints(r) }
        data["fg"] = .object(fgo)
        let maxWin = max(0, min(50, try Req.optInt(req, "windows", 8)))
        if maxWin > 0 {
            let others = backend.windows(includeCloaked: false).filter { $0.hwnd != fg.hwnd }.prefix(maxWin)
            data["others"] = .array(others.map { .string($0.minimized ? "[\($0.hwnd)] \($0.processName): \($0.title) (min)" : "[\($0.hwnd)] \($0.processName): \($0.title)") })
        }
        var target = fg.hwnd
        if let sel = try Req.optString(req, "window") { target = try resolveWindow(sel).hwnd }
        let maxEl = max(0, min(300, try Req.optInt(req, "elements", 25)))
        var region: [Int]? = nil
        if let rv = Req.present(req, "rect") { let r = try Req.intArray(rv); if r.count == 4 { region = r } }
        if maxEl > 0 && target != 0 {
            do {
                let tree = try backend.uiTree(hwnd: target, maxDepth: 10, rawLimit: 1500)
                let snap = snapshots.build(tree: tree, hwnd: target, maxElements: min(300, maxEl * 4), region: region, diff: false)
                var els: [JSON] = []
                var named = 0
                for e in snap["elements"]?.arrayValue ?? [] {
                    let n = e["n"]?.stringValue ?? ""
                    if n.isEmpty { continue }
                    named += 1
                    if named > maxEl { break }
                    var line = "\(e["id"]?.stringValue ?? "") \(e["t"]?.stringValue ?? "") \"\(n.count > 60 ? String(n.prefix(60)) + "…" : n)\""
                    if let v = e["val"]?.stringValue, !v.isEmpty { line += " = \"\(v.count > 40 ? String(v.prefix(40)) + "…" : v)\"" }
                    if e["off"] != nil { line += " (offscreen)" }
                    if e["en"] != nil { line += " (disabled)" }
                    els.append(.string(line))
                }
                data["elements"] = .array(els)
                data["elementsTotal"] = .int(snap["elements"]?.arrayValue?.count ?? 0)
                if named == 0 { data["hint"] = .string("the Accessibility API sees no named controls here (custom-drawn UI): use pixel/histogram or a region screenshot") }
            } catch {
                data["elementsError"] = .string(Agent.describe(error).message)
            }
        }
        if try Req.optBool(req, "ocr", false) { data["ocrError"] = .string("OCR is not implemented in the macOS desktop-agent \(macAgentVersion)") }
        return .object(data)
    }
}
