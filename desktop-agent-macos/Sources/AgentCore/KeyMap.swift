import Foundation

/// Key names of the Windows agent (DesktopOps.KeyNames) mapped to macOS virtual key codes
/// (kVK_* of Carbon's Events.h, ANSI layout). Pure data so it is unit-tested on Linux.
public enum KeyMap {
    public enum Modifier: String { case control, option, shift, command, function }

    public struct Key: Equatable {
        public let code: UInt16
        public let modifier: Modifier?
        public init(_ code: UInt16, _ modifier: Modifier? = nil) { self.code = code; self.modifier = modifier }
    }

    /// Lower-case name -> key. Windows names first; macOS aliases after.
    public static let names: [String: Key] = {
        var m: [String: Key] = [
            "ctrl": Key(0x3B, .control), "control": Key(0x3B, .control),
            "alt": Key(0x3A, .option), "shift": Key(0x38, .shift),
            // Windows "win"/"meta" is the OS key: on a Mac that is Command.
            "win": Key(0x37, .command), "windows": Key(0x37, .command), "meta": Key(0x37, .command),
            "enter": Key(0x24), "return": Key(0x24), "tab": Key(0x30), "esc": Key(0x35), "escape": Key(0x35),
            "space": Key(0x31), "backspace": Key(0x33), "bksp": Key(0x33), "delete": Key(0x75), "del": Key(0x75),
            "insert": Key(0x72), "ins": Key(0x72), "home": Key(0x73), "end": Key(0x77),
            "pageup": Key(0x74), "pgup": Key(0x74), "pagedown": Key(0x79), "pgdn": Key(0x79),
            "up": Key(0x7E), "down": Key(0x7D), "left": Key(0x7B), "right": Key(0x7C),
            "capslock": Key(0x39),
            "f1": Key(0x7A), "f2": Key(0x78), "f3": Key(0x63), "f4": Key(0x76), "f5": Key(0x60), "f6": Key(0x61),
            "f7": Key(0x62), "f8": Key(0x64), "f9": Key(0x65), "f10": Key(0x6D), "f11": Key(0x67), "f12": Key(0x6F),
            "f13": Key(0x69), "f14": Key(0x6B), "f15": Key(0x71), "f16": Key(0x6A), "f17": Key(0x40), "f18": Key(0x4F),
            "f19": Key(0x50), "f20": Key(0x5A),
            // macOS names (extensions; the Windows agent rejects them)
            "cmd": Key(0x37, .command), "command": Key(0x37, .command),
            "opt": Key(0x3A, .option), "option": Key(0x3A, .option),
            "fn": Key(0x3F, .function),
            "forwarddelete": Key(0x75),
        ]
        let letters: [(Character, UInt16)] = [
            ("a", 0x00), ("s", 0x01), ("d", 0x02), ("f", 0x03), ("h", 0x04), ("g", 0x05), ("z", 0x06), ("x", 0x07),
            ("c", 0x08), ("v", 0x09), ("b", 0x0B), ("q", 0x0C), ("w", 0x0D), ("e", 0x0E), ("r", 0x0F), ("y", 0x10),
            ("t", 0x11), ("1", 0x12), ("2", 0x13), ("3", 0x14), ("4", 0x15), ("6", 0x16), ("5", 0x17), ("9", 0x19),
            ("7", 0x1A), ("8", 0x1C), ("0", 0x1D), ("o", 0x1F), ("u", 0x20), ("i", 0x22), ("p", 0x23), ("l", 0x25),
            ("j", 0x26), ("k", 0x28), ("n", 0x2D), ("m", 0x2E),
        ]
        for (c, code) in letters { m[String(c)] = Key(code) }
        return m
    }()

    /// Keys the Windows agent knows that a Mac keyboard does not have.
    public static let notOnMac: Set<String> = ["printscreen", "prtsc", "numlock", "pause", "scrolllock",
                                               "f21", "f22", "f23", "f24"]

    /// Windows virtual-key codes ("vk:0x41") -> key name, for the keys above.
    static let vkToName: [UInt16: String] = {
        var m: [UInt16: String] = [
            0x11: "ctrl", 0x12: "alt", 0x10: "shift", 0x5B: "win", 0x5C: "win",
            0xA0: "shift", 0xA1: "shift", 0xA2: "ctrl", 0xA3: "ctrl", 0xA4: "alt", 0xA5: "alt",
            0x0D: "enter", 0x09: "tab", 0x1B: "esc", 0x20: "space", 0x08: "backspace", 0x2E: "delete",
            0x2D: "insert", 0x24: "home", 0x23: "end", 0x21: "pageup", 0x22: "pagedown",
            0x26: "up", 0x28: "down", 0x25: "left", 0x27: "right", 0x14: "capslock",
        ]
        for i in 0..<20 { m[UInt16(0x70 + i)] = "f\(i + 1)" }
        for c in UInt16(0x41)...UInt16(0x5A) { m[c] = String(UnicodeScalar(UInt8(c + 0x20))) }
        for c in UInt16(0x30)...UInt16(0x39) { m[c] = String(UnicodeScalar(UInt8(c))) }
        return m
    }()

    /// Windows set-1 scan codes ("scan:0x11" = W) -> key name, the keys games use.
    static let scanToName: [UInt16: String] = {
        var m: [UInt16: String] = [
            0x01: "esc", 0x0E: "backspace", 0x0F: "tab", 0x1C: "enter", 0x1D: "ctrl", 0x2A: "shift", 0x36: "shift",
            0x38: "alt", 0x39: "space", 0x3A: "capslock", 0x57: "f11", 0x58: "f12",
            0x48: "up", 0x50: "down", 0x4B: "left", 0x4D: "right",
        ]
        for (i, c) in Array("1234567890").enumerated() { m[UInt16(0x02 + i)] = String(c) }
        for (i, c) in Array("qwertyuiop").enumerated() { m[UInt16(0x10 + i)] = String(c) }
        for (i, c) in Array("asdfghjkl").enumerated() { m[UInt16(0x1E + i)] = String(c) }
        for (i, c) in Array("zxcvbnm").enumerated() { m[UInt16(0x2C + i)] = String(c) }
        for i in 0..<10 { m[UInt16(0x3B + i)] = "f\(i + 1)" }
        return m
    }()

    /// Windows ResolveKey: a key name or one letter/digit.
    public static func resolve(_ name: String) throws -> Key {
        let n = name.trimmingCharacters(in: .whitespaces).lowercased()
        if let k = names[n] { return k }
        if notOnMac.contains(n) { throw OpError("key '\(name)' does not exist on a Mac keyboard") }
        throw OpError("unknown key name '\(name)'")
    }

    /// Windows ResolveKeyToken: a name, "vk:0x41" / "vk:65", or "scan:0x1E" / "scan:30".
    /// macOS extension: "mac:0x24" = a raw macOS virtual key code.
    public static func resolveToken(_ token: String) throws -> Key {
        let t = token.trimmingCharacters(in: .whitespaces)
        let lower = t.lowercased()
        func num(_ v: Substring) throws -> UInt16 {
            let s = String(v)
            let parsed = s.lowercased().hasPrefix("0x") ? UInt16(s.dropFirst(2), radix: 16) : UInt16(s)
            guard let p = parsed else { throw OpError("bad key code '\(s)'", type: "FormatException") }
            return p
        }
        if lower.hasPrefix("vk:") {
            let code = try num(t.dropFirst(3))
            guard let n = vkToName[code] else { throw OpError("virtual-key 0x\(String(code, radix: 16)) has no macOS equivalent") }
            return try resolve(n)
        }
        if lower.hasPrefix("scan:") {
            let code = try num(t.dropFirst(5))
            guard let n = scanToName[code] else { throw OpError("scan code 0x\(String(code, radix: 16)) has no macOS equivalent") }
            return try resolve(n)
        }
        if lower.hasPrefix("mac:") {
            let code = try num(t.dropFirst(4))
            return Key(code, modifierFor(code))
        }
        return try resolve(t)
    }

    static func modifierFor(_ code: UInt16) -> Modifier? {
        switch code {
        case 0x3B, 0x3E: return .control
        case 0x3A, 0x3D: return .option
        case 0x38, 0x3C: return .shift
        case 0x37, 0x36: return .command
        case 0x3F: return .function
        default: return nil
        }
    }

    /// Windows PressChord: "ctrl+shift+t" -> keys (pressed in order, released in reverse).
    public static func parseChord(_ chord: String) throws -> [Key] {
        let parts = chord.split(separator: "+").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
        if parts.isEmpty { throw OpError("empty key chord") }
        return try parts.map(resolve)
    }
}
