import Foundation

extension Agent {
    static let conditionKeys = ["process", "window", "uiaText", "pixel", "regionDominant", "windowExists", "windowGone", "text", "textRect", "textLang", "not"]

    static let stepControlKeys: Set<String> = [
        "do", "delay", "precond", "expect", "precondTimeoutMs", "expectTimeoutMs",
        "pixel", "regionDominant", "pixelChanged", "regionChanged", "settle",
        "windowExists", "windowGone", "textRect", "textLang", "not",
    ]

    static func subRequest(_ step: JObject) -> JObject {
        var sub = JObject()
        for (k, v) in step where !stepControlKeys.contains(k) { sub[k] = v }
        return sub
    }

    // MARK: conditions (Windows ConditionMet)
    func conditionMet(_ cond: JObject, _ observed: inout String) throws -> Bool {
        let fg = backend.foreground()
        observed = "process=\(fg.process) title=\"\(fg.title)\""
        if let p = try Req.optString(cond, "process"), fg.process.caseInsensitiveCompare(p) != .orderedSame { return false }
        if let w = try Req.optString(cond, "window"), fg.title.range(of: w, options: .caseInsensitive) == nil { return false }
        if let u = try Req.optString(cond, "uiaText") {
            if fg.hwnd == 0 || !backend.uiContainsText(hwnd: fg.hwnd, text: u) { return false }
        }
        if case .array(let pa)? = cond["pixel"], pa.count >= 3 {
            let px = try Req.int(pa[0], "pixel"), py = try Req.int(pa[1], "pixel")
            let wantS = pa[2].stringValue ?? ""
            let want = try Agent.parseHex(wantS)
            let tol = pa.count >= 4 ? try Req.int(pa[3], "pixel") : 16
            let got = try pixel(px, py)
            observed += " pixel(\(px),\(py))=\(Agent.hex(got)) want \(wantS)±\(tol)"
            if !Agent.colorClose(got, want, tol) { return false }
        }
        if case .array(let ra)? = cond["regionDominant"], ra.count >= 5 {
            let rx = try Req.int(ra[0], ""), ry = try Req.int(ra[1], ""), rw = try Req.int(ra[2], ""), rh = try Req.int(ra[3], "")
            let wantS = ra[4].stringValue ?? ""
            let want = try Agent.parseHex(wantS)
            let tol = ra.count >= 6 ? try Req.int(ra[5], "") : 16
            let minFrac = ra.count >= 7 ? (ra[6].doubleValue ?? 0.5) : 0.5
            let img = try backend.captureRGBA(x: rx, y: ry, w: rw, h: rh)
            var hit = 0
            for yy in 0..<img.height { for xx in 0..<img.width where Agent.colorClose(img.rgb(xx, yy), want, tol) { hit += 1 } }
            let frac = Double(hit) / Double(max(1, img.width * img.height))
            observed += " regionFrac(\(rx),\(ry),\(rw)x\(rh))=\(String(format: "%.3f", frac)) want >=\(String(format: "%.2f", minFrac)) of \(wantS)±\(tol)"
            if frac < minFrac { return false }
        }
        if let want = try Req.optString(cond, "windowExists") {
            let hit = backend.windows(includeCloaked: false).first { $0.title.range(of: want, options: .caseInsensitive) != nil }
            observed += hit.map { " windowExists(\"\(want)\")=[\($0.hwnd)] \"\($0.title)\"" } ?? " windowExists(\"\(want)\")=none"
            if hit == nil { return false }
        }
        if let want = try Req.optString(cond, "windowGone") {
            let hit = backend.windows(includeCloaked: false).first { $0.title.range(of: want, options: .caseInsensitive) != nil }
            observed += hit.map { " windowGone(\"\(want)\") still open: [\($0.hwnd)] \"\($0.title)\"" } ?? " windowGone(\"\(want)\")=yes"
            if hit != nil { return false }
        }
        if Req.present(cond, "text") != nil { throw notSupported("condition 'text' (OCR)") }
        if case .object(let neg)? = cond["not"] {
            var negObs = ""
            let inner = try conditionMet(neg, &negObs)
            observed += " not(\(negObs.trimmingCharacters(in: .whitespaces)))=\(inner ? "held -> fail" : "ok")"
            if inner { return false }
        }
        return true
    }

    func waitForCondition(_ cond: JObject, _ timeoutMs: Int, _ observed: inout String) throws -> Bool {
        let t0 = Agent.monotonicMs()
        while true {
            if try conditionMet(cond, &observed) { return true }
            if Agent.monotonicMs() - t0 >= Double(timeoutMs) { return false }
            sleepMs(150)
        }
    }

    /// The screen area a condition looks at (for failure evidence), or nil.
    func condRect(_ cond: JObject) -> [Int]? {
        func ints(_ v: JSON?, _ n: Int) -> [Int]? {
            guard let a = v?.arrayValue, a.count >= n else { return nil }
            var out: [Int] = []
            for e in a.prefix(n) { guard let i = e.intValue else { return nil }; out.append(i) }
            return out
        }
        if let t = cond["textRect"]?.arrayValue, t.count == 4, let r = ints(cond["textRect"], 4) { return r }
        for k in ["regionDominant", "regionChanged"] { if let r = ints(cond[k], 4) { return r } }
        for k in ["pixel", "pixelChanged"] { if let p = ints(cond[k], 2) { return [p[0] - 80, p[1] - 60, 160, 120] } }
        if case .object(let n)? = cond["not"] { return condRect(n) }
        return nil
    }

    /// Small half-scale JPG of where a failed check looked (or the foreground window). Best effort.
    func failShot(_ rect: [Int]?) -> String? {
        let r: [Int]
        if let rr = rect { r = rr }
        else if let fr = backend.foregroundRect(), fr[2] > 0, fr[3] > 0 { r = fr }
        else { let v = backend.virtualScreen(); r = [v.x, v.y, v.w, v.h] }
        let v = backend.virtualScreen()
        let x0 = max(v.x, r[0]), y0 = max(v.y, r[1]), x1 = min(v.x + v.w, r[0] + r[2]), y1 = min(v.y + v.h, r[1] + r[3])
        guard x1 - x0 >= 4, y1 - y0 >= 4 else { return nil }
        return (try? captureScreenshot(x0, y0, x1 - x0, y1 - y0, out: nil, format: "jpg", quality: 70, scale: 0.5, save: true, prefix: "fail"))?.path
    }

    func evaluateCheckpoint(_ step: JObject, baseline: RGBAImage?, vx: Int, vy: Int) throws {
        var cond = JObject()
        for k in Agent.conditionKeys { if let v = step[k] { cond[k] = v } }
        var obs = ""
        if cond.count > 0, try !conditionMet(cond, &obs) { throw OpError("checkpoint failed: \(obs)") }
        if case .array(let pc)? = step["pixelChanged"], pc.count >= 2 {
            guard let base = baseline else { throw OpError("pixelChanged checkpoint: no baseline captured") }
            let px = try Req.int(pc[0], ""), py = try Req.int(pc[1], "")
            let tol = pc.count >= 3 ? try Req.int(pc[2], "") : 24
            let before = base.rgb(px - vx, py - vy)
            let now = try pixel(px, py)
            if Agent.colorClose(now, before, tol) { throw OpError("checkpoint failed: pixel(\(px),\(py)) did not change (still \(Agent.hex(now)))") }
        }
        if case .array(let rc)? = step["regionChanged"], rc.count >= 4 {
            guard let base = baseline else { throw OpError("regionChanged checkpoint: no baseline captured") }
            let rx = try Req.int(rc[0], ""), ry = try Req.int(rc[1], ""), rw = try Req.int(rc[2], ""), rh = try Req.int(rc[3], "")
            let minFrac = rc.count >= 5 ? (rc[4].doubleValue ?? 0.01) : 0.01
            let cur = try backend.captureRGBA(x: rx, y: ry, w: rw, h: rh)
            var diff = 0
            for yy in 0..<cur.height {
                for xx in 0..<cur.width where !Agent.colorClose(cur.rgb(xx, yy), base.rgb(rx - vx + xx, ry - vy + yy), 24) { diff += 1 }
            }
            let frac = Double(diff) / Double(max(1, cur.width * cur.height))
            if frac < minFrac { throw OpError("checkpoint failed: region(\(rx),\(ry),\(rw)x\(rh)) changed fraction \(String(format: "%.4f", frac)) < \(minFrac)") }
        }
    }

    /// Windows DryRunStep: move along the intended geometry, never press.
    func dryRunStep(_ step: JObject, _ doAction: String) throws -> String {
        switch doAction {
        case "path":
            var sub = Agent.subRequest(step)
            let r1 = sub.remove("pressureProfile"), r2 = sub.remove("peakPressure"), r3 = sub.remove("pressure")
            var had = r1 || r2 || r3
            if case .array(let pts)? = sub["points"] {
                var stripped: [JSON] = []
                for p in pts { if case .array(let a) = p, a.count >= 2 { if a.count >= 3 { had = true }; stripped.append(.array([a[0], a[1]])) } }
                sub["points"] = .array(stripped)
            }
            _ = try dispatchDesktop("path", &sub)
            return had ? "path traced with the mouse (pen pressure NOT applied in dry-run)" : "path traced (a path step presses nothing)"
        case "pen-stroke", "pen-down", "pen-move", "pen-up":
            return "skipped in dry-run (a pen step would draw)"
        case "raw":
            return "skipped in dry-run (raw is not supported on macOS)"
        case "click", "drag", "scroll", "move":
            if let x = step["x"]?.intValue, let y = step["y"]?.intValue {
                try backend.moveMouse(x: x, y: y)
                return "cursor moved to the target; the press was simulated"
            }
            if doAction == "drag", let x = step["x1"]?.intValue, let y = step["y1"]?.intValue {
                try backend.moveMouse(x: x, y: y)
                return "cursor moved to the drag start; the drag was simulated"
            }
            return "skipped in dry-run (element target cannot be traced safely)"
        case "focus", "screenshot", "snapshot", "pixel", "histogram", "windows", "monitors":
            var sub = Agent.subRequest(step)
            _ = try dispatchDesktop(doAction, &sub)
            return "executed in dry-run (read-only / focus)"
        default:
            return "skipped in dry-run"
        }
    }

    static func receiptPoints(_ step: JObject, _ doAction: String, _ pts: inout [(Int, Int)]) {
        if doAction == "path" || doAction == "pen-stroke", case .array(let arr)? = step["points"] {
            for p in arr { if case .array(let xy) = p, xy.count >= 2, let x = xy[0].intValue, let y = xy[1].intValue { pts.append((x, y)) } }
        } else if doAction == "click", let x = step["x"]?.intValue, let y = step["y"]?.intValue {
            pts.append((x, y))
        } else if doAction == "drag" {
            if let x = step["x1"]?.intValue, let y = step["y1"]?.intValue { pts.append((x, y)) }
            if let x = step["x2"]?.intValue, let y = step["y2"]?.intValue { pts.append((x, y)) }
        }
    }

    /// Windows RunSequence. Each step {"do":action, ...params..., "delay": ms waited BEFORE the step}.
    func runSequence(_ steps: [JSON], dryRun: Bool, guardHwnd: Int64, wantReceipt: Bool, inline: Bool) throws -> JObject {
        var report: [JSON] = []
        let tTotal = Agent.monotonicMs()
        var executed = 0
        var failedError: String? = nil, failedCode: String? = nil
        var failedRect: [Int]? = nil
        var failedAt = -1
        let v = backend.virtualScreen()
        let needBaseline = steps.contains { s in
            guard case .object(let o) = s else { return false }
            return o["do"]?.stringValue == "checkpoint" && (o.contains("pixelChanged") || o.contains("regionChanged"))
        }
        let baseline = needBaseline ? try backend.captureRGBA(x: v.x, y: v.y, w: v.w, h: v.h) : nil
        var receiptPts: [(Int, Int)] = []

        stepLoop: for i in 0..<steps.count {
            let stepObj = steps[i].objectValue ?? JObject()
            let doAction = stepObj["do"]?.stringValue ?? ""
            let delay = stepObj["delay"]?.intValue ?? 0
            if delay > 0 { sleepMs(Double(delay)) }
            let startMs = Agent.monotonicMs() - tTotal
            let s0 = Agent.monotonicMs()
            var note: String? = nil
            do {
                if guardHwnd != 0 && backend.foreground().hwnd != guardHwnd {
                    throw OpError("foreground stolen: bound hwnd \(guardHwnd) is no longer in front; sequence aborted before step \(i) ('\(doAction)')")
                }
                if ["sequence", "step", "stop-server", "ping", "status"].contains(doAction) {
                    throw OpError("action '\(doAction)' is not allowed inside a sequence")
                }
                if doAction == "checkpoint" {
                    try evaluateCheckpoint(stepObj, baseline: baseline, vx: v.x, vy: v.y)
                    note = "checkpoint passed"
                } else if dryRun {
                    note = try dryRunStep(stepObj, doAction)
                } else {
                    if case .object(let pre)? = stepObj["precond"] {
                        let tmo = stepObj["precondTimeoutMs"]?.intValue ?? 3000
                        var obs = ""
                        if try !waitForCondition(pre, tmo, &obs) {
                            throw SequenceStepError(code: "PRECOND_FAILED", message: "precondition not met within \(tmo)ms: \(pre.json.serialized()) (observed: \(obs))", rect: condRect(pre))
                        }
                    }
                    var sub = Agent.subRequest(stepObj)
                    _ = try dispatchDesktop(doAction, &sub)
                    if let st = stepObj["settle"] {
                        var sreq = JObject([("action", .string("wait-stable"))])
                        if case .object(let so) = st { for (k, val) in so { sreq[k] = val } }
                        else { sreq["stableMs"] = st }
                        if sreq["rect"] == nil, let fr = backend.foregroundRect(), fr[2] > 0 { sreq["rect"] = .ints(fr) }
                        do { _ = try dispatchDesktop("wait-stable", &sreq) }
                        catch let ae as AgentError {
                            throw SequenceStepError(code: "SETTLE_TIMEOUT", message: ae.message, rect: sreq["rect"]?.arrayValue?.compactMap { $0.intValue })
                        }
                    }
                    if case .object(let exp)? = stepObj["expect"] {
                        let tmo = stepObj["expectTimeoutMs"]?.intValue ?? 5000
                        var obs = ""
                        if try !waitForCondition(exp, tmo, &obs) {
                            throw SequenceStepError(code: "EXPECT_FAILED", message: "expectation not met within \(tmo)ms: \(exp.json.serialized()) (observed: \(obs))", rect: condRect(exp))
                        }
                    }
                    Agent.receiptPoints(stepObj, doAction, &receiptPts)
                }
                executed += 1
            } catch {
                failedAt = i
                let msg = Agent.describe(error).message
                failedError = msg
                if let se = error as? SequenceStepError { failedCode = se.code; failedRect = se.rect }
                else if let ae = error as? AgentError { failedCode = ae.code }
                else { failedCode = doAction == "checkpoint" ? "CHECKPOINT_FAILED" : "STEP_FAILED" }
                if failedRect == nil && doAction == "checkpoint" { failedRect = condRect(stepObj) }
                report.append(.obj([("i", .int(i)), ("do", .string(doAction)), ("startMs", .num(Agent.round2(startMs))),
                                    ("durationMs", .num(Agent.round2(Agent.monotonicMs() - s0))), ("ok", .bool(false)), ("error", .string(msg))]))
                break stepLoop
            }
            var entry = JObject([("i", .int(i)), ("do", .string(doAction)), ("startMs", .num(Agent.round2(startMs))),
                                 ("durationMs", .num(Agent.round2(Agent.monotonicMs() - s0))), ("ok", .bool(true))])
            if let n = note { entry["note"] = .string(n) }
            report.append(.object(entry))
        }
        if var fe = failedError {
            // safety net (Windows force-releases the pen): never leave keys or buttons held after a failure
            let rel = backend.releaseAll()
            if let n = rel["releasedCount"]?.intValue, n > 0 { fe += " (\(n) held key(s)/button(s) force-released)" }
            failedError = fe
        }
        let totalMs = Agent.monotonicMs() - tTotal
        log("sequence", "steps=\(steps.count) executed=\(executed) totalMs=\(String(format: "%.1f", totalMs))" + (dryRun ? " (dry-run)" : "")
            + (failedError.map { " FAILED at \(failedAt): \($0)" } ?? ""), ok: failedError == nil, error: failedError)
        var result = JObject([("steps", .array(report)), ("executed", .int(executed)), ("totalMs", .num(Agent.round2(totalMs)))])
        if dryRun { result["dryRun"] = .bool(true) }
        if let fe = failedError {
            result["failedAt"] = .int(failedAt); result["error"] = .string(fe); result["code"] = .string(failedCode ?? "STEP_FAILED")
            if !dryRun, let fp = failShot(failedRect) {
                result["failShot"] = .string(fp)
                if inline, let fb = try? Data(contentsOf: URL(fileURLWithPath: fp)), fb.count <= InlineImage.maxBytes {
                    InlineImage.add(to: &result, data: fb, format: "jpg", prefix: "failShotImage")
                }
            }
        }
        if wantReceipt && !dryRun && !receiptPts.isEmpty {
            let pad = 24
            let xs = receiptPts.map { $0.0 }, ys = receiptPts.map { $0.1 }
            let bx = max(v.x, xs.min()! - pad), by = max(v.y, ys.min()! - pad)
            let ex = min(v.x + v.w, xs.max()! + pad), ey = min(v.y + v.h, ys.max()! + pad)
            if ex - bx >= 4 && ey - by >= 4 {
                let shot = inline
                    ? try? captureScreenshot(bx, by, ex - bx, ey - by, out: nil, format: "jpg", quality: 80, scale: 1.0, save: true, wantData: true)
                    : try? captureScreenshot(bx, by, ex - bx, ey - by, out: nil)
                if let s = shot {
                    var rc = JObject([("path", .string(s.path)), ("x", .int(bx)), ("y", .int(by)), ("width", .int(ex - bx)), ("height", .int(ey - by))])
                    if inline, let d = s.data, d.count <= InlineImage.maxBytes { InlineImage.add(to: &rc, data: d, format: s.format) }
                    result["receipt"] = .object(rc)
                }
            }
        }
        return result
    }

    /// Windows "step" (1.7.1): optional steps -> settle -> (inline JPEG) capture, in one request.
    func stepAction(_ req: JObject) throws -> JSON {
        try ensureUnlocked("step")
        let parsed = StepSpec.parse(req)
        guard parsed.error == nil, let settle = parsed.settle, let spec = parsed.shot else {
            throw AgentError("BAD_ARGUMENT", parsed.error ?? "bad step options", hint: "capabilities --command step (usage)")
        }
        let t0 = Agent.monotonicMs()
        var res = JObject()
        var failed = false
        if let stn = Req.present(req, "steps") {
            guard case .array(let steps) = stn else {
                throw AgentError("BAD_ARGUMENT", "step: 'steps' must be an array of sequence steps", hint: "e.g. [{\"do\":\"key\",\"keys\":\"w\"}]")
            }
            if !steps.isEmpty {
                let guardHwnd = try Req.optInt64(req, "guardHwnd") ?? Req.optInt64(req, "hwnd") ?? 0
                let seq = try runSequence(steps, dryRun: false, guardHwnd: guardHwnd, wantReceipt: false, inline: false)
                if let e = seq["error"] {
                    failed = true
                    res["error"] = e
                    res["code"] = seq["code"] ?? .null
                    res["failedAt"] = seq["failedAt"] ?? .null
                    res["sequence"] = .object(seq)
                } else if try Req.optBool(req, "verbose", false) {
                    res["sequence"] = .object(seq)
                } else {
                    res["sequence"] = .obj([("executed", seq["executed"] ?? .int(0)), ("totalMs", seq["totalMs"] ?? .int(0))])
                }
            }
        }
        var shotReq = JObject()
        if let r = spec.rect { shotReq["rect"] = .ints(r) }
        if let c = spec.client { shotReq["client"] = .string(c) }
        if let w = spec.window { shotReq["window"] = .string(w) }
        let region = try resolveRegion(shotReq)
        var sres = JObject([("mode", .string(failed ? "skipped" : settle.mode))])
        if !failed && settle.mode == SettleSpec.fixed {
            if settle.ms > 0 { sleepMs(Double(settle.ms)) }
            sres["ms"] = .int(settle.ms)
        } else if !failed && settle.mode == SettleSpec.stable {
            var sr = (region.x, region.y, region.w, region.h)
            if settle.rect != nil || settle.client != nil || settle.window != nil {
                var rreq = JObject()
                if let r = settle.rect { rreq["rect"] = .ints(r) }
                if let c = settle.client { rreq["client"] = .string(c) }
                if let w = settle.window { rreq["window"] = .string(w) }
                let rr = try resolveRegion(rreq)
                sr = (rr.x, rr.y, rr.w, rr.h)
            }
            let st = try waitStableCore(sr.0, sr.1, sr.2, sr.3, stableMs: settle.stableMs, timeoutMs: settle.timeoutMs)
            sres["stable"] = .bool(st.stable); sres["waitedMs"] = .int(st.waitedMs); sres["changes"] = .int(st.changes)
            if !st.stable { sres["note"] = .string("region kept changing for \(settle.timeoutMs) ms; captured anyway (for games use settle {\"ms\":n} or a static HUD rect)") }
        }
        res["settle"] = .object(sres)
        let shot = try captureScreenshot(region.x, region.y, region.w, region.h, out: nil, format: spec.format, quality: spec.quality,
                                         scale: spec.scale, save: spec.save, wantData: spec.inline)
        var shotObj = JObject([("scope", .string(region.scope)), ("x", .int(region.x)), ("y", .int(region.y)), ("srcWidth", .int(region.w)), ("srcHeight", .int(region.h)),
                               ("width", .int(shot.width)), ("height", .int(shot.height)), ("format", .string(shot.format)), ("captureMs", .int(shot.elapsedMs))])
        try attachImage(&shotObj, shot, inline: spec.inline)
        res["shot"] = .object(shotObj)
        res["totalMs"] = .int(Int(Agent.monotonicMs() - t0))
        return .object(res)
    }

    // MARK: paste (Windows: clipboard set -> readback -> settle -> last guard -> Ctrl+V; on macOS Cmd+V)
    struct ClipCheck {
        var kind: String
        var attempts: Int
        var backChars: Int
        var firstDiffAt: Int
        var seqChanged: Bool
        var error: String?
        var seqAfterSet: Int
        var json: JSON {
            var o = JObject([("kind", .string(kind)), ("attempts", .int(attempts)), ("backChars", .int(backChars))])
            if firstDiffAt >= 0 { o["firstDiffAt"] = .int(firstDiffAt) }
            if seqChanged { o["changedByOther"] = .bool(true) }
            if let e = error { o["error"] = .string(e) }
            return .object(o)
        }
    }

    static func normClip(_ s: String) -> String {
        var t = s.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n")
        while t.hasSuffix("\u{0}") { t.removeLast() }
        return t
    }

    func clipboardSetAndVerify(_ text: String) -> ClipCheck {
        if !backend.clipboardSet(text) {
            return ClipCheck(kind: "set-failed", attempts: 0, backChars: 0, firstDiffAt: -1, seqChanged: false, error: "NSPasteboard refused the write", seqAfterSet: backend.clipboardChangeCount())
        }
        let seq0 = backend.clipboardChangeCount()
        var back: String? = nil
        var attempts = 0
        for w in [0, 30, 60, 120, 250, 400] {
            if w > 0 { sleepMs(Double(w)) }
            attempts += 1
            back = backend.clipboardGet()
            if back == text { return ClipCheck(kind: "exact", attempts: attempts, backChars: text.utf16.count, firstDiffAt: -1, seqChanged: false, error: nil, seqAfterSet: seq0) }
        }
        let seqChanged = backend.clipboardChangeCount() != seq0
        guard let b = back, !b.isEmpty else {
            return ClipCheck(kind: seqChanged ? "overwritten" : "unreadable", attempts: attempts, backChars: 0, firstDiffAt: -1, seqChanged: seqChanged, error: nil, seqAfterSet: seq0)
        }
        if Agent.normClip(b) == Agent.normClip(text) {
            return ClipCheck(kind: "normalized", attempts: attempts, backChars: b.utf16.count, firstDiffAt: -1, seqChanged: seqChanged, error: nil, seqAfterSet: seq0)
        }
        let bu = Array(b.utf16), tu = Array(text.utf16)
        var d = 0
        while d < bu.count && d < tu.count && bu[d] == tu[d] { d += 1 }
        return ClipCheck(kind: seqChanged ? "overwritten" : "different", attempts: attempts, backChars: bu.count, firstDiffAt: d, seqChanged: seqChanged, error: nil, seqAfterSet: seq0)
    }

    func paste(_ req: JObject) throws -> JSON {
        try ensureUnlocked("paste")
        let text = try Req.string(req, "text")
        let verify = (try Req.optString(req, "verify") ?? "strict").lowercased()
        let fallback = (try Req.optString(req, "fallback") ?? "none").lowercased()
        if verify != "strict" && verify != "lenient" { throw AgentError("BAD_ARGUMENT", "paste --verify must be 'strict' or 'lenient'") }
        if fallback != "none" && fallback != "type" { throw AgentError("BAD_ARGUMENT", "paste --fallback must be 'none' or 'type'") }
        let settleMs = try Req.optInt(req, "settleMs", 80)
        var chk = clipboardSetAndVerify(text)
        var proceed = chk.kind == "exact" || (verify == "lenient" && (chk.kind == "normalized" || chk.kind == "unreadable"))
        var settle: JObject? = nil
        if proceed && settleMs > 0 {
            // macOS has no clipboard lock to wait for: wait the settle time and note whether it changed meanwhile.
            let c0 = backend.clipboardChangeCount()
            let t0 = Agent.monotonicMs()
            sleepMs(Double(settleMs))
            var s = JObject([("waitedMs", .int(Int(Agent.monotonicMs() - t0))), ("free", .bool(true))])
            if backend.clipboardChangeCount() != c0 { s["changedMeanwhile"] = .bool(true) }
            settle = s
        }
        if proceed && backend.clipboardChangeCount() != chk.seqAfterSet {
            let now = backend.clipboardGet() ?? ""
            if now != text && !(verify == "lenient" && Agent.normClip(now) == Agent.normClip(text)) {
                proceed = false
                chk.kind = "overwritten"; chk.seqChanged = true; chk.backChars = now.utf16.count
            }
        }
        if proceed {
            try pressChord("cmd+v")
            var ok = JObject([("pasted", .bool(true)), ("method", .string("paste")), ("chars", .int(text.utf16.count)),
                              ("verified", .bool(chk.kind == "exact")), ("readback", chk.json)])
            if let s = settle { ok["settle"] = .object(s) }
            if chk.kind != "exact" { ok["warning"] = .string("pasted with readback '\(chk.kind)' (verify=lenient)") }
            return .object(ok)
        }
        if fallback == "type" {
            try backend.typeText(text)
            return .obj([("pasted", .bool(false)), ("typed", .bool(true)), ("method", .string("type")), ("chars", .int(text.utf16.count)),
                         ("fallbackReason", .string(chk.kind)), ("readback", chk.json)])
        }
        let code: String
        switch chk.kind {
        case "set-failed", "busy": code = "PASTE_CLIPBOARD_BUSY"
        case "unreadable": code = "PASTE_READBACK_UNREADABLE"
        case "overwritten": code = "PASTE_CLIPBOARD_OVERWRITTEN"
        default: code = "PASTE_READBACK_MISMATCH"
        }
        throw AgentError(code, "clipboard readback \(chk.kind); refusing to paste (nothing was pressed)",
                         hint: "retry with --fallback type (types the same text instead), or use: type <text>"
                            + ((chk.kind == "unreadable" || chk.kind == "normalized") ? "; --verify lenient would accept this readback" : ""),
                         detail: chk.json.objectValue)
    }
}
