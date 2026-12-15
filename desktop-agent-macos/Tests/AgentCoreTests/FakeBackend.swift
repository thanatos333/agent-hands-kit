import Foundation
@testable import AgentCore

/// A desktop that records every input call, so the protocol layer is tested without a screen.
final class FakeBackend: DesktopBackend {
    var calls: [String] = []
    var locked = false
    var fg = ForegroundInfo(hwnd: 101, pid: 500, process: "TextEdit", title: "Untitled")
    var wins: [WinInfo] = [
        WinInfo(hwnd: 101, title: "Untitled", className: "com.apple.TextEdit", pid: 500, processName: "TextEdit",
                x: 100, y: 80, width: 800, height: 600, minimized: false, foreground: true, cloaked: false, client: [100, 136, 800, 544]),
        WinInfo(hwnd: 202, title: "Notes — Shopping", className: "com.apple.Notes", pid: 600, processName: "Notes",
                x: 0, y: 0, width: 1200, height: 900, minimized: false, foreground: false, cloaked: false, client: [0, 56, 1200, 844]),
        WinInfo(hwnd: 303, title: "Notes — Work", className: "com.apple.Notes", pid: 600, processName: "Notes",
                x: 50, y: 50, width: 600, height: 400, minimized: true, foreground: false, cloaked: false, client: nil),
    ]
    var focusResult = true
    var clipboard: String? = nil
    var changeCount = 0
    var clipboardReadOverride: String? = nil
    var screen = (x: 0, y: 0, w: 2880, h: 1800)
    var frame: UInt8 = 0
    var animate = false
    var lastCapture: (x: Int, y: Int, w: Int, h: Int, scale: Double, format: String, quality: Int)?
    var bigImage = false
    var heldButtons = Set<String>()
    var tree: UITree? = nil

    func log(_ s: String) { calls.append(s) }

    func lockState() -> (locked: Bool, desktop: String) { (locked, locked ? "Locked" : "Default") }
    func idleSeconds() -> Double { 12.34 }
    func foreground() -> ForegroundInfo { fg }
    func foregroundRect() -> [Int]? { [100, 80, 800, 600] }
    func windows(includeCloaked: Bool) -> [WinInfo] { wins }
    func focus(hwnd: Int64) -> Bool {
        log("focus \(hwnd)")
        if focusResult, let w = wins.first(where: { $0.hwnd == hwnd }) { fg = ForegroundInfo(hwnd: hwnd, pid: w.pid, process: w.processName, title: w.title) }
        return focusResult
    }
    func virtualScreen() -> (x: Int, y: Int, w: Int, h: Int) { screen }
    func monitors() -> [JSON] { [.obj([("index", .int(0)), ("primary", .bool(true))])] }
    func statusExtras() -> JObject {
        JObject([("workingSetMB", .num(12.5)), ("privateMemoryMB", .num(10.0)),
                 ("permissions", .obj([("accessibility", .bool(true)), ("screenRecording", .bool(false))])), ("pixelScale", .num(2))])
    }
    func capture(x: Int, y: Int, w: Int, h: Int, scale: Double, format: String, quality: Int) throws -> EncodedImage {
        lastCapture = (x, y, w, h, scale, format, quality)
        let ow = max(1, Int((Double(w) * scale).rounded())), oh = max(1, Int((Double(h) * scale).rounded()))
        let size = bigImage ? InlineImage.maxBytes + 10 : 16
        return EncodedImage(data: Data(repeating: format == "jpg" ? 0xFF : 0x89, count: size), width: ow, height: oh, format: format)
    }
    func captureRGBA(x: Int, y: Int, w: Int, h: Int) throws -> RGBAImage {
        if animate { frame &+= 1 }
        return RGBAImage(width: w, height: h, pixels: [UInt8](repeating: frame, count: w * h * 4))
    }
    func moveMouse(x: Int, y: Int) throws { log("move \(x),\(y)") }
    func mouseButton(_ button: String, down: Bool, clickState: Int) throws {
        log("\(button) \(down ? "down" : "up") \(clickState)")
        if down { heldButtons.insert(button) } else { heldButtons.remove(button) }
    }
    func moveRelative(dx: Int, dy: Int) throws { log("rel \(dx),\(dy)") }
    func scroll(x: Int, y: Int, delta: Int, horizontal: Bool) throws { log("wheel \(delta)\(horizontal ? " h" : "")") }
    func key(_ key: KeyMap.Key, down: Bool) throws { log("key 0x\(String(key.code, radix: 16)) \(down ? "down" : "up")") }
    func typeText(_ text: String) throws { log("type \(text)") }
    func releaseAll() -> JObject {
        let n = heldButtons.count
        heldButtons.removeAll()
        return JObject([("released", .bool(true)), ("releasedCount", .int(n))])
    }
    func clipboardSet(_ text: String) -> Bool { clipboard = text; changeCount += 1; log("clip-set"); return true }
    func clipboardGet() -> String? { clipboardReadOverride ?? clipboard }
    func clipboardChangeCount() -> Int { changeCount }
    func launch(app: String, args: String?) throws -> Int { log("launch \(app)"); return 4242 }
    func closeWindow(hwnd: Int64) throws -> Bool { wins.removeAll { $0.hwnd == hwnd }; return true }
    func uiTree(hwnd: Int64, maxDepth: Int, rawLimit: Int) throws -> UITree {
        if let t = tree { return t }
        throw OpError("no tree")
    }
    func uiContainsText(hwnd: Int64, text: String) -> Bool { text == "Save" }
    func clickElement(_ handle: AnyObject, button: String, count: Int) throws -> (how: String, name: String, type: String) {
        let name = (handle as? Box)?.name ?? "?"
        log("press \(name)"); return ("invoke", name, "Button")
    }
    func setElementValue(_ handle: AnyObject, text: String) throws -> String { "value-pattern" }
    func scrollElementIntoView(_ handle: AnyObject) throws {}
}

final class Box { let name: String; init(_ n: String) { name = n } }

func makeAgent(_ fake: FakeBackend = FakeBackend()) -> (Agent, FakeBackend, String) {
    let dir = NSTemporaryDirectory() + "ahk-test-" + UUID().uuidString
    let agent = Agent(config: AgentConfig(port: 0, baseDir: dir), backend: fake)
    agent.sleepMs = { _ in }
    _ = try! agent.loadOrCreateToken()
    return (agent, fake, dir)
}

extension Agent {
    /// Send a request with the right token; returns the payload.
    func call(_ body: String, token: String? = nil) -> JObject {
        handle(tokenHeader: token ?? self.token, body: Data(body.utf8)).payload
    }
}
