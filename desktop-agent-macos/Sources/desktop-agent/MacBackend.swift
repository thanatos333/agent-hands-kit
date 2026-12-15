#if os(macOS)
import Foundation
import AppKit
import ApplicationServices
import CoreGraphics
import ImageIO
import Carbon
import ScreenCaptureKit
import AgentCore

/// The macOS desktop. API coordinates are "pixels" = global display points x pixelScale (the main
/// display's backing scale, 2 on Retina), so they match the screenshot's pixels like on Windows.
/// CGEvent / AX use points: point = pixel / pixelScale.
final class MacBackend: DesktopBackend {
    private let lock = NSLock()
    private var heldButtons = Set<String>()
    private var heldKeys: [UInt16: AgentCore.KeyMap.Key] = [:]
    private var modifiers: CGEventFlags = []
    private let source = CGEventSource(stateID: .hidSystemState)

    // MARK: geometry
    var pixelScale: Double {
        let main = CGMainDisplayID()
        if let mode = CGDisplayCopyDisplayMode(main), mode.width > 0 { return max(1, Double(mode.pixelWidth) / Double(mode.width)) }
        return 1
    }
    func toPoint(_ x: Int, _ y: Int) -> CGPoint { let s = pixelScale; return CGPoint(x: Double(x) / s, y: Double(y) / s) }
    func toPx(_ r: CGRect) -> [Int] {
        let s = pixelScale
        return [Int((r.origin.x * s).rounded()), Int((r.origin.y * s).rounded()), Int((r.size.width * s).rounded()), Int((r.size.height * s).rounded())]
    }
    func displays() -> [CGDirectDisplayID] {
        var count: UInt32 = 0
        CGGetActiveDisplayList(0, nil, &count)
        var ids = [CGDirectDisplayID](repeating: 0, count: Int(max(count, 1)))
        CGGetActiveDisplayList(count, &ids, &count)
        return Array(ids.prefix(Int(count)))
    }
    func desktopPoints() -> CGRect { displays().map { CGDisplayBounds($0) }.reduce(CGRect.null) { $0.union($1) } }

    func virtualScreen() -> (x: Int, y: Int, w: Int, h: Int) {
        let p = toPx(desktopPoints())
        return (p[0], p[1], p[2], p[3])
    }

    func monitors() -> [JSON] {
        let main = CGMainDisplayID()
        return displays().enumerated().map { i, d in
            let b = CGDisplayBounds(d)
            let mode = CGDisplayCopyDisplayMode(d)
            let scale = (mode.map { Double($0.pixelWidth) / Double(max(1, $0.width)) }) ?? 1
            let px = toPx(b)
            return .obj([("index", .int(i)), ("id", .int(Int(d))), ("primary", .bool(d == main)),
                         ("x", .int(px[0])), ("y", .int(px[1])), ("width", .int(px[2])), ("height", .int(px[3])),
                         ("points", .ints([Int(b.origin.x), Int(b.origin.y), Int(b.size.width), Int(b.size.height)])),
                         ("backingScale", .num(scale)), ("apiPixelScale", .num(pixelScale)),
                         ("dpi", .int(Int(72 * scale)))])
        }
    }

    // MARK: state
    func lockState() -> (locked: Bool, desktop: String) {
        guard let d = CGSessionCopyCurrentDictionary() as? [String: Any] else { return (true, "<unavailable>") }
        if (d["CGSSessionScreenIsLocked"] as? Bool) == true { return (true, "Locked") }
        if let on = d["kCGSSessionOnConsoleKey"] as? Bool, !on { return (true, "NotOnConsole") }
        return (false, "Default")
    }

    func idleSeconds() -> Double {
        let types: [CGEventType] = [.mouseMoved, .keyDown, .leftMouseDown, .rightMouseDown, .scrollWheel, .flagsChanged]
        return types.map { CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: $0) }.min() ?? -1
    }

    func statusExtras() -> JObject {
        var info = mach_task_basic_info()
        var count = mach_msg_type_number_t(MemoryLayout<mach_task_basic_info>.size / MemoryLayout<integer_t>.size)
        let kr = withUnsafeMutablePointer(to: &info) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) { task_info(mach_task_self_, task_flavor_t(MACH_TASK_BASIC_INFO), $0, &count) }
        }
        let mb = kr == KERN_SUCCESS ? (Double(info.resident_size) / 1048576 * 10).rounded() / 10 : 0
        let v = ProcessInfo.processInfo.operatingSystemVersion
        var captureBackend = "CGWindowListCreateImage"
        if #available(macOS 14.0, *) { captureBackend = "ScreenCaptureKit" }
        return JObject([
            ("workingSetMB", .num(mb)), ("privateMemoryMB", .num(mb)),
            ("permissions", .obj([("accessibility", .bool(AXIsProcessTrusted())), ("screenRecording", .bool(CGPreflightScreenCaptureAccess()))])),
            ("secureInput", .bool(IsSecureEventInputEnabled())),
            ("pixelScale", .num(pixelScale)),
            ("osVersion", .string("\(v.majorVersion).\(v.minorVersion).\(v.patchVersion)")),
            ("captureBackend", .string(captureBackend)),
            ("executable", .string(Bundle.main.executablePath ?? CommandLine.arguments[0])),
        ])
    }

    func requireAccessibility() throws {
        if !AXIsProcessTrusted() {
            throw AgentError("PERMISSION_DENIED", "Accessibility permission is not granted to desktop-agent: macOS drops synthetic input and hides the UI tree",
                             hint: "System Settings > Privacy & Security > Accessibility: enable desktop-agent (or run: desktop-agent permissions --prompt), then restart the server")
        }
    }
    func requireScreenRecording() throws {
        if !CGPreflightScreenCaptureAccess() {
            throw AgentError("PERMISSION_DENIED", "Screen Recording permission is not granted to desktop-agent: screenshots would only show the wallpaper",
                             hint: "System Settings > Privacy & Security > Screen Recording: enable desktop-agent (or run: desktop-agent permissions --prompt), then restart the server")
        }
    }

    // MARK: windows (CGWindowList + AX for titles / minimized state)
    struct RawWin { let id: Int64; let pid: Int; let owner: String; let name: String; let bounds: CGRect; let onScreen: Bool; let layer: Int }

    func rawWindows() -> [RawWin] {
        guard let list = CGWindowListCopyWindowInfo([.optionAll, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return [] }
        var out: [RawWin] = []
        for w in list {
            let layer = w[kCGWindowLayer as String] as? Int ?? 0
            guard let num = w[kCGWindowNumber as String] as? Int, let pid = w[kCGWindowOwnerPID as String] as? Int,
                  let bd = w[kCGWindowBounds as String], let rect = CGRect(dictionaryRepresentation: bd as! CFDictionary) else { continue }
            if (w[kCGWindowAlpha as String] as? Double ?? 1) <= 0 { continue }
            out.append(RawWin(id: Int64(num), pid: pid, owner: w[kCGWindowOwnerName as String] as? String ?? "",
                              name: w[kCGWindowName as String] as? String ?? "", bounds: rect,
                              onScreen: w[kCGWindowIsOnscreen as String] as? Bool ?? false, layer: layer))
        }
        return out
    }

    struct AXWin { let el: AXUIElement; let title: String; let frame: CGRect; let minimized: Bool; let hasClose: Bool }

    func axWindows(_ pid: Int) -> [AXWin] {
        let app = AXUIElementCreateApplication(pid_t(pid))
        AXUIElementSetMessagingTimeout(app, 1.0)
        guard let wins: [AXUIElement] = ax(app, kAXWindowsAttribute) else { return [] }
        return wins.map { w in
            AXWin(el: w, title: ax(w, kAXTitleAttribute) ?? "", frame: axFrame(w) ?? .zero,
                  minimized: ax(w, kAXMinimizedAttribute) ?? false, hasClose: (ax(w, kAXCloseButtonAttribute) as AXUIElement?) != nil)
        }
    }

    /// The AX window that is this CG window: same frame (and title when both are known).
    func matchAX(_ r: RawWin, _ axw: [AXWin]) -> AXWin? {
        func near(_ a: CGRect, _ b: CGRect) -> Bool { abs(a.minX - b.minX) < 2 && abs(a.minY - b.minY) < 2 && abs(a.width - b.width) < 2 && abs(a.height - b.height) < 2 }
        let byFrame = axw.filter { near($0.frame, r.bounds) }
        if byFrame.count == 1 { return byFrame[0] }
        if !r.name.isEmpty, let t = (byFrame.isEmpty ? axw : byFrame).first(where: { $0.title == r.name }) { return t }
        return byFrame.first
    }

    func windows(includeCloaked: Bool) -> [WinInfo] {
        let raws = rawWindows().filter { $0.layer == 0 && $0.bounds.width > 1 && $0.bounds.height > 1 }
        let fgId = frontRaw()?.id ?? 0
        var axCache: [Int: [AXWin]] = [:]
        var out: [WinInfo] = []
        let trusted = AXIsProcessTrusted()
        for r in raws {
            let axw: [AXWin]
            if trusted { if let c = axCache[r.pid] { axw = c } else { axw = axWindows(r.pid); axCache[r.pid] = axw } } else { axw = [] }
            let m = matchAX(r, axw)
            let title = !r.name.isEmpty ? r.name : (m?.title ?? "")
            if title.isEmpty { continue }
            let minimized = !r.onScreen && (m?.minimized ?? false)
            let cloaked = !r.onScreen && !minimized
            if cloaked && !includeCloaked { continue }
            if !r.onScreen && m == nil { continue }      // off-screen CG leftovers with no real window behind them
            let app = NSRunningApplication(processIdentifier: pid_t(r.pid))
            let px = toPx(r.bounds)
            var client: [Int]? = nil
            if let mm = m {
                let inset: CGFloat = mm.hasClose ? 28 : 0   // standard title bar (approximation)
                client = toPx(CGRect(x: r.bounds.minX, y: r.bounds.minY + inset, width: r.bounds.width, height: max(0, r.bounds.height - inset)))
            }
            out.append(WinInfo(hwnd: r.id, title: title, className: app?.bundleIdentifier ?? "", pid: r.pid,
                               processName: app?.localizedName ?? r.owner,
                               x: px[0], y: px[1], width: px[2], height: px[3], minimized: minimized,
                               foreground: r.id == fgId, cloaked: cloaked, client: client))
        }
        return out
    }

    func frontRaw() -> RawWin? {
        let raws = rawWindows().filter { $0.layer == 0 && $0.onScreen && $0.bounds.width > 1 && $0.bounds.height > 1 }
        if let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier, let w = raws.first(where: { $0.pid == Int(pid) }) { return w }
        return raws.first
    }

    func foreground() -> ForegroundInfo {
        guard let r = frontRaw() else { return .none }
        var title = r.name
        if title.isEmpty, AXIsProcessTrusted() {
            let app = AXUIElementCreateApplication(pid_t(r.pid))
            AXUIElementSetMessagingTimeout(app, 0.5)
            if let fw: AXUIElement = ax(app, kAXFocusedWindowAttribute) { title = ax(fw, kAXTitleAttribute) ?? "" }
        }
        let name = NSRunningApplication(processIdentifier: pid_t(r.pid))?.localizedName ?? r.owner
        return ForegroundInfo(hwnd: r.id, pid: r.pid, process: name, title: title)
    }

    func foregroundRect() -> [Int]? { frontRaw().map { toPx($0.bounds) } }

    func focus(hwnd: Int64) -> Bool {
        guard let r = rawWindows().first(where: { $0.id == hwnd }) else { return false }
        let app = NSRunningApplication(processIdentifier: pid_t(r.pid))
        if app?.isHidden == true { app?.unhide() }
        if AXIsProcessTrusted() {
            let axApp = AXUIElementCreateApplication(pid_t(r.pid))
            if let m = matchAX(r, axWindows(r.pid)) {
                if m.minimized { AXUIElementSetAttributeValue(m.el, kAXMinimizedAttribute as CFString, kCFBooleanFalse) }
                AXUIElementPerformAction(m.el, kAXRaiseAction as CFString)
                AXUIElementSetAttributeValue(m.el, kAXMainAttribute as CFString, kCFBooleanTrue)
            }
            AXUIElementSetAttributeValue(axApp, kAXFrontmostAttribute as CFString, kCFBooleanTrue)
        }
        app?.activate(options: [.activateAllWindows])
        usleep(120_000)
        return foreground().hwnd == hwnd
    }

    // MARK: capture
    func cgImage(x: Int, y: Int, w: Int, h: Int) throws -> CGImage {
        try requireScreenRecording()
        if w <= 0 || h <= 0 { throw OpError("invalid capture size \(w)x\(h)") }
        let s = pixelScale
        let rect = CGRect(x: Double(x) / s, y: Double(y) / s, width: Double(w) / s, height: Double(h) / s)
        if #available(macOS 14.0, *) {
            if let img = try? sckCapture(rect, pixelW: w, pixelH: h) { return img }
        }
        guard let img = CGWindowListCreateImage(rect, .optionOnScreenOnly, kCGNullWindowID, [.bestResolution]) else {
            throw OpError("screen capture failed (CGWindowListCreateImage returned nothing)")
        }
        return img
    }

    @available(macOS 14.0, *)
    func sckCapture(_ rect: CGRect, pixelW: Int, pixelH: Int) throws -> CGImage {
        // The display that holds most of the rect; the capture is clipped to it.
        let ids = displays()
        guard let best = ids.max(by: { CGDisplayBounds($0).intersection(rect).area < CGDisplayBounds($1).intersection(rect).area }) else {
            throw OpError("no display")
        }
        let sem = DispatchSemaphore(value: 0)
        var content: SCShareableContent?
        var err: Error?
        SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: true) { c, e in content = c; err = e; sem.signal() }
        sem.wait()
        guard let display = content?.displays.first(where: { $0.displayID == best }) else { throw err ?? OpError("display not shareable") }
        let db = CGDisplayBounds(best)
        let local = rect.intersection(db).offsetBy(dx: -db.minX, dy: -db.minY)
        let cfg = SCStreamConfiguration()
        cfg.sourceRect = local
        cfg.width = max(1, pixelW)
        cfg.height = max(1, pixelH)
        cfg.showsCursor = false
        cfg.captureResolution = .best
        let filter = SCContentFilter(display: display, excludingWindows: [])
        var image: CGImage?
        SCScreenshotManager.captureImage(contentFilter: filter, configuration: cfg) { img, e in image = img; err = e; sem.signal() }
        sem.wait()
        guard let img = image else { throw err ?? OpError("ScreenCaptureKit returned no image") }
        return img
    }

    func capture(x: Int, y: Int, w: Int, h: Int, scale: Double, format: String, quality: Int) throws -> EncodedImage {
        let img = try cgImage(x: x, y: y, w: w, h: h)
        let ow = max(1, Int((Double(w) * scale).rounded())), oh = max(1, Int((Double(h) * scale).rounded()))
        var out = img
        if img.width != ow || img.height != oh {
            let cs = CGColorSpace(name: CGColorSpace.sRGB)!
            guard let ctx = CGContext(data: nil, width: ow, height: oh, bitsPerComponent: 8, bytesPerRow: 0, space: cs,
                                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { throw OpError("cannot scale image") }
            ctx.interpolationQuality = .high
            ctx.draw(img, in: CGRect(x: 0, y: 0, width: ow, height: oh))
            guard let scaled = ctx.makeImage() else { throw OpError("cannot scale image") }
            out = scaled
        }
        let data = NSMutableData()
        let jpg = format == "jpg"
        guard let dest = CGImageDestinationCreateWithData(data as CFMutableData, (jpg ? "public.jpeg" : "public.png") as CFString, 1, nil) else {
            throw OpError("cannot create image encoder")
        }
        let props: [CFString: Any] = jpg ? [kCGImageDestinationLossyCompressionQuality: Double(quality) / 100.0] : [:]
        CGImageDestinationAddImage(dest, out, props as CFDictionary)
        guard CGImageDestinationFinalize(dest) else { throw OpError("image encoding failed") }
        return EncodedImage(data: data as Data, width: ow, height: oh, format: jpg ? "jpg" : "png")
    }

    func captureRGBA(x: Int, y: Int, w: Int, h: Int) throws -> RGBAImage {
        let img = try cgImage(x: x, y: y, w: w, h: h)
        var buf = [UInt8](repeating: 0, count: w * h * 4)
        try buf.withUnsafeMutableBytes { p in
            guard let ctx = CGContext(data: p.baseAddress, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w * 4,
                                      space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else {
                throw OpError("cannot create bitmap \(w)x\(h)")
            }
            ctx.interpolationQuality = .none
            ctx.draw(img, in: CGRect(x: 0, y: 0, width: w, height: h))
        }
        return RGBAImage(width: w, height: h, pixels: buf)
    }

    // MARK: mouse
    func cursor() -> CGPoint { CGEvent(source: nil)?.location ?? .zero }

    func post(_ e: CGEvent?) throws {
        guard let e = e else { throw OpError("CGEvent could not be created") }
        e.flags = e.flags.union(modifiers)
        e.post(tap: .cghidEventTap)
    }

    func moveMouse(x: Int, y: Int) throws {
        try requireAccessibility()
        let p = toPoint(x, y)
        lock.lock(); let held = heldButtons; lock.unlock()
        let (type, btn): (CGEventType, CGMouseButton) =
            held.contains("left") ? (.leftMouseDragged, .left) : held.contains("right") ? (.rightMouseDragged, .right)
            : held.contains("middle") ? (.otherMouseDragged, .center) : (.mouseMoved, .left)
        try post(CGEvent(mouseEventSource: source, mouseType: type, mouseCursorPosition: p, mouseButton: btn))
    }

    func mouseButton(_ button: String, down: Bool, clickState: Int) throws {
        try requireAccessibility()
        let (type, btn): (CGEventType, CGMouseButton)
        switch (button, down) {
        case ("left", true): (type, btn) = (.leftMouseDown, .left)
        case ("left", false): (type, btn) = (.leftMouseUp, .left)
        case ("right", true): (type, btn) = (.rightMouseDown, .right)
        case ("right", false): (type, btn) = (.rightMouseUp, .right)
        case ("middle", true): (type, btn) = (.otherMouseDown, .center)
        case ("middle", false): (type, btn) = (.otherMouseUp, .center)
        default: throw OpError("unknown mouse button '\(button)'")
        }
        let e = CGEvent(mouseEventSource: source, mouseType: type, mouseCursorPosition: cursor(), mouseButton: btn)
        e?.setIntegerValueField(.mouseEventClickState, value: Int64(max(1, clickState)))
        try post(e)
        lock.lock(); if down { heldButtons.insert(button) } else { heldButtons.remove(button) }; lock.unlock()
    }

    /// Relative move: the cursor moves by (dx, dy) API pixels and the event carries the raw (dx, dy)
    /// as its delta fields (what games reading mouse deltas see). Not verified on hardware.
    func moveRelative(dx: Int, dy: Int) throws {
        try requireAccessibility()
        let s = pixelScale
        let cur = cursor()
        let bounds = desktopPoints()
        let np = CGPoint(x: min(max(cur.x + Double(dx) / s, bounds.minX), bounds.maxX - 1),
                         y: min(max(cur.y + Double(dy) / s, bounds.minY), bounds.maxY - 1))
        lock.lock(); let held = heldButtons; lock.unlock()
        let (type, btn): (CGEventType, CGMouseButton) =
            held.contains("left") ? (.leftMouseDragged, .left) : held.contains("right") ? (.rightMouseDragged, .right)
            : held.contains("middle") ? (.otherMouseDragged, .center) : (.mouseMoved, .left)
        let e = CGEvent(mouseEventSource: source, mouseType: type, mouseCursorPosition: np, mouseButton: btn)
        e?.setIntegerValueField(.mouseEventDeltaX, value: Int64(dx))
        e?.setIntegerValueField(.mouseEventDeltaY, value: Int64(dy))
        try post(e)
    }

    /// Windows wheel units (120 = one notch, positive = up / right) -> line scroll events.
    func scroll(x: Int, y: Int, delta: Int, horizontal: Bool) throws {
        try requireAccessibility()
        var lines = Int32((Double(delta) / 120).rounded(.toNearestOrAwayFromZero))
        if lines == 0 && delta != 0 { lines = delta > 0 ? 1 : -1 }
        let e = horizontal
            ? CGEvent(scrollWheelEvent2Source: source, units: .line, wheelCount: 2, wheel1: 0, wheel2: -lines, wheel3: 0)
            : CGEvent(scrollWheelEvent2Source: source, units: .line, wheelCount: 1, wheel1: lines, wheel2: 0, wheel3: 0)
        try post(e)
    }

    // MARK: keyboard
    static func flag(_ m: AgentCore.KeyMap.Modifier) -> CGEventFlags {
        switch m {
        case .control: return .maskControl
        case .option: return .maskAlternate
        case .shift: return .maskShift
        case .command: return .maskCommand
        case .function: return .maskSecondaryFn
        }
    }

    func key(_ key: AgentCore.KeyMap.Key, down: Bool) throws {
        try requireAccessibility()
        guard let e = CGEvent(keyboardEventSource: source, virtualKey: CGKeyCode(key.code), keyDown: down) else { throw OpError("CGEvent could not be created") }
        lock.lock()
        if let m = key.modifier {
            if down { modifiers.insert(MacBackend.flag(m)) } else { modifiers.remove(MacBackend.flag(m)) }
            e.type = .flagsChanged
        }
        if down { heldKeys[key.code] = key } else { heldKeys.removeValue(forKey: key.code) }
        e.flags = modifiers
        lock.unlock()
        e.post(tap: .cghidEventTap)
    }

    func typeText(_ text: String) throws {
        try requireAccessibility()
        var n = 0
        for ch in text {
            if ch == "\r\n" || ch == "\n" || ch == "\r" { try key(AgentCore.KeyMap.Key(0x24), down: true); try key(AgentCore.KeyMap.Key(0x24), down: false) }
            else if ch == "\t" { try key(AgentCore.KeyMap.Key(0x30), down: true); try key(AgentCore.KeyMap.Key(0x30), down: false) }
            else {
                let units = Array(String(ch).utf16)
                for down in [true, false] {
                    guard let e = CGEvent(keyboardEventSource: source, virtualKey: 0, keyDown: down) else { throw OpError("CGEvent could not be created") }
                    e.flags = []
                    units.withUnsafeBufferPointer { e.keyboardSetUnicodeString(stringLength: units.count, unicodeString: $0.baseAddress!) }
                    e.post(tap: .cghidEventTap)
                }
            }
            n += 1
            if n % 50 == 0 { usleep(5000) }
        }
    }

    func releaseAll() -> JObject {
        lock.lock()
        let buttons = heldButtons, keys = Array(heldKeys.values)
        lock.unlock()
        for b in buttons { try? mouseButton(b, down: false, clickState: 1) }
        for k in keys { try? key(k, down: false) }
        lock.lock(); modifiers = []; lock.unlock()
        return JObject([("released", .bool(true)), ("releasedCount", .int(buttons.count + keys.count)),
                        ("buttons", .array(buttons.sorted().map { .string($0) })), ("keys", .ints(keys.map { Int($0.code) }))])
    }

    // MARK: clipboard
    func clipboardSet(_ text: String) -> Bool {
        let pb = NSPasteboard.general
        pb.clearContents()
        return pb.setString(text, forType: .string)
    }
    func clipboardGet() -> String? { NSPasteboard.general.string(forType: .string) }
    func clipboardChangeCount() -> Int { NSPasteboard.general.changeCount }

    // MARK: launch / close
    func launch(app: String, args: String?) throws -> Int {
        let argv = MacBackend.splitArgs(args ?? "")
        if app.contains("://") {
            guard let url = URL(string: app), NSWorkspace.shared.open(url) else { throw OpError("failed to open '\(app)'") }
            return 0
        }
        let fm = FileManager.default
        var appURL: URL? = nil
        let expanded = (app as NSString).expandingTildeInPath
        var isDir: ObjCBool = false
        if fm.fileExists(atPath: expanded, isDirectory: &isDir) {
            if !isDir.boolValue || !expanded.hasSuffix(".app") {
                if isDir.boolValue {
                    guard NSWorkspace.shared.open(URL(fileURLWithPath: expanded)) else { throw OpError("failed to open '\(app)'") }
                    return 0
                }
                let p = Process()
                p.executableURL = URL(fileURLWithPath: expanded)
                p.arguments = argv
                p.currentDirectoryURL = URL(fileURLWithPath: NSHomeDirectory())
                try p.run()
                return Int(p.processIdentifier)
            }
            appURL = URL(fileURLWithPath: expanded)
        } else if let u = NSWorkspace.shared.urlForApplication(withBundleIdentifier: app) {
            appURL = u
        } else {
            let name = app.hasSuffix(".app") ? app : app + ".app"
            for dir in ["/Applications", "/System/Applications", "/System/Applications/Utilities", "/Applications/Utilities", NSHomeDirectory() + "/Applications"] {
                let p = (dir as NSString).appendingPathComponent(name)
                if fm.fileExists(atPath: p) { appURL = URL(fileURLWithPath: p); break }
            }
        }
        guard let url = appURL else { throw OpError("failed to start '\(app)': no such application, file or bundle id") }
        let cfg = NSWorkspace.OpenConfiguration()
        cfg.arguments = argv
        cfg.activates = true
        let sem = DispatchSemaphore(value: 0)
        var pid = 0
        var failure: Error?
        NSWorkspace.shared.openApplication(at: url, configuration: cfg) { a, e in pid = Int(a?.processIdentifier ?? 0); failure = e; sem.signal() }
        if sem.wait(timeout: .now() + 30) == .timedOut { throw OpError("launching '\(app)' timed out") }
        if let e = failure { throw OpError("failed to start '\(app)': \(e.localizedDescription)") }
        return pid
    }

    static func splitArgs(_ s: String) -> [String] {
        var out: [String] = [], cur = "", quote: Character? = nil, has = false
        for c in s {
            if let q = quote { if c == q { quote = nil } else { cur.append(c) } }
            else if c == "\"" || c == "'" { quote = c; has = true }
            else if c == " " { if has || !cur.isEmpty { out.append(cur); cur = ""; has = false } }
            else { cur.append(c) }
        }
        if has || !cur.isEmpty { out.append(cur) }
        return out
    }

    func closeWindow(hwnd: Int64) throws -> Bool {
        try requireAccessibility()
        guard let r = rawWindows().first(where: { $0.id == hwnd }), let m = matchAX(r, axWindows(r.pid)) else { return false }
        guard let btn: AXUIElement = ax(m.el, kAXCloseButtonAttribute) else { return false }
        return AXUIElementPerformAction(btn, kAXPressAction as CFString) == .success
    }

    // MARK: accessibility tree (snapshot)
    final class AXBox { let el: AXUIElement; init(_ e: AXUIElement) { el = e } }

    static let roleMap: [String: String] = [
        "AXButton": "Button", "AXTextField": "Edit", "AXTextArea": "Edit", "AXSecureTextField": "Edit", "AXSearchField": "Edit",
        "AXStaticText": "Text", "AXCheckBox": "CheckBox", "AXRadioButton": "RadioButton", "AXPopUpButton": "ComboBox",
        "AXComboBox": "ComboBox", "AXMenuItem": "MenuItem", "AXMenuBarItem": "MenuItem", "AXMenu": "Menu", "AXMenuBar": "MenuBar",
        "AXList": "List", "AXTable": "Table", "AXOutline": "Tree", "AXRow": "DataItem", "AXCell": "DataItem",
        "AXLink": "Hyperlink", "AXImage": "Image", "AXGroup": "Group", "AXScrollArea": "Pane", "AXWindow": "Window",
        "AXSheet": "Window", "AXDialog": "Window", "AXTabGroup": "Tab", "AXRadioGroup": "Group", "AXSlider": "Slider",
        "AXToolbar": "ToolBar", "AXSplitGroup": "Pane", "AXWebArea": "Document", "AXHeading": "Header",
        "AXProgressIndicator": "ProgressBar", "AXScrollBar": "ScrollBar", "AXDisclosureTriangle": "Button",
        "AXIncrementor": "Spinner", "AXColorWell": "Button", "AXSplitter": "Thumb", "AXValueIndicator": "Thumb",
    ]

    func axWindow(hwnd: Int64) throws -> (AXUIElement, RawWin) {
        try requireAccessibility()
        guard let r = rawWindows().first(where: { $0.id == hwnd }) else {
            throw AgentError("WINDOW_NOT_FOUND", "no visible window with hwnd \(hwnd)", hint: "the window may be closed already; run `windows` and pick a current hwnd")
        }
        guard let m = matchAX(r, axWindows(r.pid)) else { throw OpError("the Accessibility API could not attach to the window") }
        return (m.el, r)
    }

    func uiTree(hwnd: Int64, maxDepth: Int, rawLimit: Int) throws -> UITree {
        let (root, r) = try axWindow(hwnd: hwnd)
        var raw = 0
        var truncated = false
        let screens = displays().map { CGDisplayBounds($0) }
        func build(_ el: AXUIElement, _ depth: Int) -> UINode {
            raw += 1
            let n = UINode()
            n.handle = AXBox(el)
            let role: String = ax(el, kAXRoleAttribute) ?? "?"
            n.type = MacBackend.roleMap[role] ?? (role.hasPrefix("AX") ? String(role.dropFirst(2)) : role)
            let title: String = ax(el, kAXTitleAttribute) ?? ""
            let desc: String = ax(el, kAXDescriptionAttribute) ?? ""
            let valueAny: CFTypeRef? = axRaw(el, kAXValueAttribute)
            let valueStr = valueAny.flatMap { $0 as? String } ?? ""
            n.name = !title.isEmpty ? title : (!desc.isEmpty ? desc : (role == "AXStaticText" ? valueStr : ""))
            n.aid = ax(el, "AXIdentifier") ?? ""
            if let f = axFrame(el), f.width > 0 || f.height > 0 {
                n.rect = toPx(f)
                n.offscreen = !screens.contains { $0.intersects(f) }
            }
            n.enabled = ax(el, kAXEnabledAttribute) ?? true
            n.focused = ax(el, kAXFocusedAttribute) ?? false
            n.focusable = settable(el, kAXFocusedAttribute)
            var actions: CFArray?
            let names = (AXUIElementCopyActionNames(el, &actions) == .success ? actions as? [String] : nil) ?? []
            if names.contains(kAXPressAction) && role != "AXCheckBox" && role != "AXRadioButton" { n.patterns.append("invoke") }
            if settable(el, kAXValueAttribute) && role != "AXCheckBox" { n.patterns.append("value") }
            if role == "AXCheckBox" || role == "AXRadioButton" || role == "AXDisclosureTriangle" { n.patterns.append("toggle") }
            if settable(el, kAXSelectedAttribute) { n.patterns.append("select") }
            if names.contains(kAXShowMenuAction) || role == "AXPopUpButton" || role == "AXComboBox" { n.patterns.append("expand") }
            if names.contains(kAXIncrementAction) { n.patterns.append("range") }
            if names.contains("AXScrollToVisible") { n.patterns.append("scrollitem") }
            if role == "AXTextArea" || role == "AXWebArea" { n.patterns.append("text") }
            if role != "AXStaticText", !valueStr.isEmpty { n.value = valueStr.count > 120 ? String(valueStr.prefix(120)) + "…" : valueStr }
            if role == "AXCheckBox" || role == "AXRadioButton", let num = valueAny as? NSNumber {
                n.toggle = num.intValue == 1 ? "On" : num.intValue == 2 ? "Indeterminate" : "Off"
            }
            n.selected = ax(el, kAXSelectedAttribute) ?? false
            if depth >= maxDepth || raw >= rawLimit { if raw >= rawLimit { truncated = true }; return n }
            let kids: [AXUIElement] = ax(el, kAXChildrenAttribute) ?? []
            for k in kids {
                n.children.append(build(k, depth + 1))
                if raw >= rawLimit { truncated = true; break }
            }
            return n
        }
        let tree = build(root, 0)
        let app = NSRunningApplication(processIdentifier: pid_t(r.pid))
        return UITree(root: tree, rawCount: raw, truncated: truncated, className: app?.bundleIdentifier ?? "", processId: r.pid)
    }

    func uiContainsText(hwnd: Int64, text: String) -> Bool {
        guard let (root, _) = try? axWindow(hwnd: hwnd) else { return false }
        var queue: [(AXUIElement, Int)] = [(root, 0)]
        var seen = 0
        while !queue.isEmpty {
            let (el, depth) = queue.removeFirst()
            seen += 1
            if seen > 800 { break }
            for attr in [kAXTitleAttribute, kAXDescriptionAttribute, kAXValueAttribute] {
                if let s: String = ax(el, attr), s.range(of: text, options: .caseInsensitive) != nil { return true }
            }
            if depth >= 12 { continue }
            let kids: [AXUIElement] = ax(el, kAXChildrenAttribute) ?? []
            queue.append(contentsOf: kids.map { ($0, depth + 1) })
        }
        return false
    }

    func clickElement(_ handle: AnyObject, button: String, count: Int) throws -> (how: String, name: String, type: String) {
        try requireAccessibility()
        guard let b = handle as? AXBox else { throw OpError("stale element handle") }
        let role: String = ax(b.el, kAXRoleAttribute) ?? "?"
        let name: String = ax(b.el, kAXTitleAttribute) ?? ax(b.el, kAXDescriptionAttribute) ?? ""
        let type = MacBackend.roleMap[role] ?? role
        var actions: CFArray?
        let names = (AXUIElementCopyActionNames(b.el, &actions) == .success ? actions as? [String] : nil) ?? []
        if button == "left" && count == 1 && names.contains(kAXPressAction) {
            let isToggle = role == "AXCheckBox" || role == "AXRadioButton"
            if AXUIElementPerformAction(b.el, kAXPressAction as CFString) == .success { return (isToggle ? "toggle" : "invoke", name, type) }
        }
        guard let f = axFrame(b.el), f.width > 0, f.height > 0 else {
            throw OpError("element has no clickable area (offscreen or zero-size)")
        }
        let s = pixelScale
        try moveMouse(x: Int((f.midX * s).rounded()), y: Int((f.midY * s).rounded()))
        usleep(40_000)
        let btn = button == "right" || button == "middle" ? button : "left"
        for i in 0..<max(1, count) {
            try mouseButton(btn, down: true, clickState: i + 1)
            try mouseButton(btn, down: false, clickState: i + 1)
            if i + 1 < count { usleep(90_000) }
        }
        return ("coordinate", name, type)
    }

    func setElementValue(_ handle: AnyObject, text: String) throws -> String {
        try requireAccessibility()
        guard let b = handle as? AXBox else { throw OpError("stale element handle") }
        if settable(b.el, kAXValueAttribute), AXUIElementSetAttributeValue(b.el, kAXValueAttribute as CFString, text as CFString) == .success {
            return "value-pattern"
        }
        AXUIElementSetAttributeValue(b.el, kAXFocusedAttribute as CFString, kCFBooleanTrue)
        usleep(80_000)
        try typeText(text)
        return "focus+type"
    }

    func scrollElementIntoView(_ handle: AnyObject) throws {
        try requireAccessibility()
        guard let b = handle as? AXBox else { throw OpError("stale element handle") }
        if AXUIElementPerformAction(b.el, "AXScrollToVisible" as CFString) != .success {
            throw OpError("element does not support AXScrollToVisible")
        }
    }

    // MARK: AX helpers
    func axRaw(_ el: AXUIElement, _ attr: String) -> CFTypeRef? {
        var v: CFTypeRef?
        return AXUIElementCopyAttributeValue(el, attr as CFString, &v) == .success ? v : nil
    }
    func ax<T>(_ el: AXUIElement, _ attr: String) -> T? {
        guard let v = axRaw(el, attr) else { return nil }
        if T.self == AXUIElement.self { return (CFGetTypeID(v) == AXUIElementGetTypeID() ? v : nil) as? T }
        if T.self == Bool.self, let n = v as? NSNumber { return n.boolValue as? T }
        return v as? T
    }
    func settable(_ el: AXUIElement, _ attr: String) -> Bool {
        var s = DarwinBoolean(false)
        return AXUIElementIsAttributeSettable(el, attr as CFString, &s) == .success && s.boolValue
    }
    func axFrame(_ el: AXUIElement) -> CGRect? {
        guard let pv = axRaw(el, kAXPositionAttribute), let sv = axRaw(el, kAXSizeAttribute),
              CFGetTypeID(pv) == AXValueGetTypeID(), CFGetTypeID(sv) == AXValueGetTypeID() else { return nil }
        var p = CGPoint.zero, s = CGSize.zero
        AXValueGetValue(pv as! AXValue, .cgPoint, &p)
        AXValueGetValue(sv as! AXValue, .cgSize, &s)
        return CGRect(origin: p, size: s)
    }
}

extension CGRect {
    var area: CGFloat { isNull ? 0 : width * height }
}
#endif
