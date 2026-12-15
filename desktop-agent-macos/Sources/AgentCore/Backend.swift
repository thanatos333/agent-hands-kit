import Foundation

/// A window as the Windows agent reports it. On macOS hwnd is the CGWindowID.
public struct WinInfo: Equatable {
    public var hwnd: Int64
    public var title: String
    public var className: String
    public var pid: Int
    public var processName: String
    public var x: Int, y: Int, width: Int, height: Int
    public var minimized: Bool
    public var foreground: Bool
    public var cloaked: Bool
    public var client: [Int]?
    public init(hwnd: Int64, title: String, className: String, pid: Int, processName: String,
                x: Int, y: Int, width: Int, height: Int, minimized: Bool, foreground: Bool, cloaked: Bool, client: [Int]? = nil) {
        self.hwnd = hwnd; self.title = title; self.className = className; self.pid = pid; self.processName = processName
        self.x = x; self.y = y; self.width = width; self.height = height
        self.minimized = minimized; self.foreground = foreground; self.cloaked = cloaked; self.client = client
    }
}

public struct ForegroundInfo: Equatable {
    public var hwnd: Int64, pid: Int, process: String, title: String
    public init(hwnd: Int64, pid: Int, process: String, title: String) { self.hwnd = hwnd; self.pid = pid; self.process = process; self.title = title }
    public static let none = ForegroundInfo(hwnd: 0, pid: 0, process: "", title: "")
}

/// An encoded image (png or jpg) of a region, `width` x `height` pixels after scaling.
public struct EncodedImage {
    public var data: Data
    public var width: Int, height: Int
    public var format: String   // "png" | "jpg"
    public init(data: Data, width: Int, height: Int, format: String) { self.data = data; self.width = width; self.height = height; self.format = format }
}

/// Raw RGBA pixels of a region (for hashes, pixel checks, histograms).
public struct RGBAImage {
    public var width: Int, height: Int
    public var pixels: [UInt8]   // RGBA, row-major, width*height*4
    public init(width: Int, height: Int, pixels: [UInt8]) { self.width = width; self.height = height; self.pixels = pixels }
    public func rgb(_ x: Int, _ y: Int) -> (Int, Int, Int) {
        guard x >= 0, y >= 0, x < width, y < height else { return (0, 0, 0) }
        let i = (y * width + x) * 4
        return (Int(pixels[i]), Int(pixels[i + 1]), Int(pixels[i + 2]))
    }
}

/// One accessibility element as a backend sees it (UIA node equivalent). `handle` is opaque to the core.
public final class UINode {
    public var type = "?"
    public var name = ""
    public var aid = ""
    public var rect: [Int]? = nil     // [x,y,w,h] pixels, nil = empty
    public var enabled = true
    public var offscreen = false
    public var focused = false
    public var focusable = false
    public var patterns: [String] = []
    public var value = ""
    public var toggle = ""
    public var selected = false
    public var children: [UINode] = []
    public var handle: AnyObject?
    var interesting = false
    public init() {}
}

/// The result of a backend tree walk, before pruning/ID assignment (done in Snapshot.swift).
public struct UITree {
    public var root: UINode
    public var rawCount: Int
    public var truncated: Bool
    public var className: String
    public var processId: Int
    public init(root: UINode, rawCount: Int, truncated: Bool, className: String, processId: Int) {
        self.root = root; self.rawCount = rawCount; self.truncated = truncated; self.className = className; self.processId = processId
    }
}

/// Everything platform-specific. All coordinates are API pixels (= screenshot pixels); the macOS
/// backend converts to points for CGEvent / AX. Methods throw AgentError / OpError on failure.
public protocol DesktopBackend: AnyObject {
    // state
    func lockState() -> (locked: Bool, desktop: String)
    func idleSeconds() -> Double
    func foreground() -> ForegroundInfo
    func foregroundRect() -> [Int]?
    func windows(includeCloaked: Bool) -> [WinInfo]
    func focus(hwnd: Int64) -> Bool
    func virtualScreen() -> (x: Int, y: Int, w: Int, h: Int)
    func monitors() -> [JSON]
    func statusExtras() -> JObject           // platform, permissions, memory, ...
    // capture
    func capture(x: Int, y: Int, w: Int, h: Int, scale: Double, format: String, quality: Int) throws -> EncodedImage
    func captureRGBA(x: Int, y: Int, w: Int, h: Int) throws -> RGBAImage
    // mouse (moveMouse becomes a drag while a button is held)
    func moveMouse(x: Int, y: Int) throws
    func mouseButton(_ button: String, down: Bool, clickState: Int) throws
    func moveRelative(dx: Int, dy: Int) throws
    func scroll(x: Int, y: Int, delta: Int, horizontal: Bool) throws
    // keyboard
    func key(_ key: KeyMap.Key, down: Bool) throws
    func typeText(_ text: String) throws
    func releaseAll() -> JObject
    // clipboard
    func clipboardSet(_ text: String) -> Bool
    func clipboardGet() -> String?
    func clipboardChangeCount() -> Int
    // apps / UI
    func launch(app: String, args: String?) throws -> Int
    func closeWindow(hwnd: Int64) throws -> Bool
    func uiTree(hwnd: Int64, maxDepth: Int, rawLimit: Int) throws -> UITree
    func uiContainsText(hwnd: Int64, text: String) -> Bool
    func clickElement(_ handle: AnyObject, button: String, count: Int) throws -> (how: String, name: String, type: String)
    func setElementValue(_ handle: AnyObject, text: String) throws -> String
    func scrollElementIntoView(_ handle: AnyObject) throws
}
