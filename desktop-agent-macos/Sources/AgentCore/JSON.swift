import Foundation

/// A JSON value with insertion-ordered objects (like System.Text.Json's JsonObject on the
/// Windows side) and its own parser/serializer, so behaviour is identical on macOS and Linux.
public enum JSON: Equatable {
    case null
    case bool(Bool)
    case number(Double)
    case string(String)
    case array([JSON])
    case object(JObject)

    // MARK: accessors
    public subscript(key: String) -> JSON? {
        get { if case .object(let o) = self { return o[key] }; return nil }
        set { if case .object(var o) = self { o[key] = newValue; self = .object(o) } }
    }
    public var objectValue: JObject? { if case .object(let o) = self { return o }; return nil }
    public var arrayValue: [JSON]? { if case .array(let a) = self { return a }; return nil }
    public var stringValue: String? { if case .string(let s) = self { return s }; return nil }
    public var boolValue: Bool? { if case .bool(let b) = self { return b }; return nil }
    public var doubleValue: Double? { if case .number(let d) = self { return d }; return nil }
    /// An integral number that fits Int32 (what .NET GetValue<int> accepts).
    public var intValue: Int? {
        guard case .number(let d) = self, d == d.rounded(), d >= -2147483648, d <= 2147483647 else { return nil }
        return Int(d)
    }
    public var int64Value: Int64? {
        guard case .number(let d) = self, d == d.rounded(), abs(d) < 9.2e18 else { return nil }
        return Int64(d)
    }
    public var isNull: Bool { if case .null = self { return true }; return false }

    // MARK: literals
    public static func int<T: BinaryInteger>(_ v: T) -> JSON { .number(Double(v)) }
    public static func num(_ v: Double) -> JSON { .number(v) }
    public static func str(_ v: String) -> JSON { .string(v) }
    public static func obj(_ pairs: [(String, JSON)]) -> JSON { .object(JObject(pairs)) }
    public static func arr(_ items: [JSON]) -> JSON { .array(items) }
    public static func ints(_ items: [Int]) -> JSON { .array(items.map { .number(Double($0)) }) }

    // MARK: serialization (compact, like JsonNode.ToJsonString())
    public func serialized() -> String {
        var out = ""
        write(to: &out)
        return out
    }

    private func write(to out: inout String) {
        switch self {
        case .null: out += "null"
        case .bool(let b): out += b ? "true" : "false"
        case .number(let d): out += JSON.formatNumber(d)
        case .string(let s): JSON.writeString(s, to: &out)
        case .array(let a):
            out += "["
            for (i, v) in a.enumerated() { if i > 0 { out += "," }; v.write(to: &out) }
            out += "]"
        case .object(let o):
            out += "{"
            for (i, kv) in o.pairs.enumerated() {
                if i > 0 { out += "," }
                JSON.writeString(kv.0, to: &out); out += ":"; kv.1.write(to: &out)
            }
            out += "}"
        }
    }

    static func formatNumber(_ d: Double) -> String {
        if d.isNaN || d.isInfinite { return "null" }
        if d == d.rounded() && abs(d) < 1e15 { return String(Int64(d)) }
        var s = String(d)
        if s.hasSuffix(".0") { s.removeLast(2) }
        return s
    }

    static func writeString(_ s: String, to out: inout String) {
        out += "\""
        for u in s.unicodeScalars {
            switch u {
            case "\"": out += "\\\""
            case "\\": out += "\\\\"
            case "\n": out += "\\n"
            case "\r": out += "\\r"
            case "\t": out += "\\t"
            case "\u{08}": out += "\\b"
            case "\u{0C}": out += "\\f"
            default:
                if u.value < 0x20 { out += String(format: "\\u%04x", u.value) }
                else { out.unicodeScalars.append(u) }
            }
        }
        out += "\""
    }

    // MARK: parsing
    public static func parse(_ text: String) throws -> JSON {
        var p = Parser(Array(text.utf8))
        p.skipWS()
        let v = try p.value(depth: 0)
        p.skipWS()
        if p.i != p.b.count { throw JSONError.syntax("'\(p.peekChar)' is invalid after a single JSON value", p.i) }
        return v
    }

    public static func parse(data: Data) throws -> JSON {
        guard let s = String(data: data, encoding: .utf8) else { throw JSONError.syntax("body is not valid UTF-8", 0) }
        return try parse(s)
    }
}

public enum JSONError: Error, CustomStringConvertible {
    case syntax(String, Int)
    public var description: String {
        switch self { case .syntax(let m, let at): return "\(m) (byte \(at))" }
    }
}

/// Insertion-ordered JSON object.
public struct JObject: Equatable, Sequence {
    public private(set) var pairs: [(String, JSON)] = []

    public init() {}
    public init(_ pairs: [(String, JSON)]) { for (k, v) in pairs { self[k] = v } }

    public static func == (a: JObject, b: JObject) -> Bool {
        guard a.pairs.count == b.pairs.count else { return false }
        for (k, v) in a.pairs { if b[k] != v { return false } }
        return true
    }

    public var count: Int { pairs.count }
    public var keys: [String] { pairs.map { $0.0 } }
    public func contains(_ key: String) -> Bool { pairs.contains { $0.0 == key } }

    /// Setting nil removes the key (like JsonObject.Remove); setting .null stores a JSON null.
    public subscript(key: String) -> JSON? {
        get { pairs.first { $0.0 == key }?.1 }
        set {
            if let i = pairs.firstIndex(where: { $0.0 == key }) {
                if let v = newValue { pairs[i].1 = v } else { pairs.remove(at: i) }
            } else if let v = newValue {
                pairs.append((key, v))
            }
        }
    }

    @discardableResult
    public mutating func remove(_ key: String) -> Bool {
        guard let i = pairs.firstIndex(where: { $0.0 == key }) else { return false }
        pairs.remove(at: i); return true
    }

    public func makeIterator() -> IndexingIterator<[(String, JSON)]> { pairs.makeIterator() }
    public var json: JSON { .object(self) }
}

private struct Parser {
    let b: [UInt8]
    var i = 0
    init(_ b: [UInt8]) { self.b = b }

    var peekChar: String { i < b.count ? String(UnicodeScalar(b[i])) : "<end>" }

    mutating func skipWS() {
        // UTF-8 BOM at the very start
        if i == 0, b.count >= 3, b[0] == 0xEF, b[1] == 0xBB, b[2] == 0xBF { i = 3 }
        while i < b.count, b[i] == 0x20 || b[i] == 0x0A || b[i] == 0x0D || b[i] == 0x09 { i += 1 }
    }

    mutating func value(depth: Int) throws -> JSON {
        if depth > 64 { throw JSONError.syntax("the maximum depth of 64 was exceeded", i) }
        guard i < b.count else { throw JSONError.syntax("the input does not contain any JSON tokens", i) }
        switch b[i] {
        case UInt8(ascii: "{"): return try object(depth: depth)
        case UInt8(ascii: "["): return try array(depth: depth)
        case UInt8(ascii: "\""): return .string(try string())
        case UInt8(ascii: "t"): try literal("true"); return .bool(true)
        case UInt8(ascii: "f"): try literal("false"); return .bool(false)
        case UInt8(ascii: "n"): try literal("null"); return .null
        default: return try number()
        }
    }

    mutating func literal(_ s: String) throws {
        let u = Array(s.utf8)
        guard i + u.count <= b.count, Array(b[i..<(i + u.count)]) == u else {
            throw JSONError.syntax("'\(peekChar)' is an invalid start of a value", i)
        }
        i += u.count
    }

    mutating func object(depth: Int) throws -> JSON {
        i += 1
        var o = JObject()
        skipWS()
        if i < b.count, b[i] == UInt8(ascii: "}") { i += 1; return .object(o) }
        while true {
            skipWS()
            guard i < b.count, b[i] == UInt8(ascii: "\"") else { throw JSONError.syntax("expected a property name", i) }
            let k = try string()
            skipWS()
            guard i < b.count, b[i] == UInt8(ascii: ":") else { throw JSONError.syntax("expected ':'", i) }
            i += 1
            skipWS()
            let v = try value(depth: depth + 1)
            o[k] = v   // duplicate keys: last one wins
            skipWS()
            guard i < b.count else { throw JSONError.syntax("unexpected end of object", i) }
            if b[i] == UInt8(ascii: ",") { i += 1; continue }
            if b[i] == UInt8(ascii: "}") { i += 1; return .object(o) }
            throw JSONError.syntax("expected ',' or '}'", i)
        }
    }

    mutating func array(depth: Int) throws -> JSON {
        i += 1
        var a: [JSON] = []
        skipWS()
        if i < b.count, b[i] == UInt8(ascii: "]") { i += 1; return .array(a) }
        while true {
            skipWS()
            a.append(try value(depth: depth + 1))
            skipWS()
            guard i < b.count else { throw JSONError.syntax("unexpected end of array", i) }
            if b[i] == UInt8(ascii: ",") { i += 1; continue }
            if b[i] == UInt8(ascii: "]") { i += 1; return .array(a) }
            throw JSONError.syntax("expected ',' or ']'", i)
        }
    }

    mutating func hex4() throws -> UInt32 {
        guard i + 4 <= b.count, let v = UInt32(String(decoding: b[i..<(i + 4)], as: UTF8.self), radix: 16) else {
            throw JSONError.syntax("invalid \\u escape", i)
        }
        i += 4
        return v
    }

    mutating func string() throws -> String {
        i += 1
        var bytes: [UInt8] = []
        while true {
            guard i < b.count else { throw JSONError.syntax("unterminated string", i) }
            let c = b[i]
            if c == UInt8(ascii: "\"") { i += 1; break }
            if c < 0x20 { throw JSONError.syntax("control character in string", i) }
            if c == UInt8(ascii: "\\") {
                i += 1
                guard i < b.count else { throw JSONError.syntax("unterminated escape", i) }
                let e = b[i]; i += 1
                switch e {
                case UInt8(ascii: "\""): bytes.append(0x22)
                case UInt8(ascii: "\\"): bytes.append(0x5C)
                case UInt8(ascii: "/"): bytes.append(0x2F)
                case UInt8(ascii: "b"): bytes.append(0x08)
                case UInt8(ascii: "f"): bytes.append(0x0C)
                case UInt8(ascii: "n"): bytes.append(0x0A)
                case UInt8(ascii: "r"): bytes.append(0x0D)
                case UInt8(ascii: "t"): bytes.append(0x09)
                case UInt8(ascii: "u"):
                    var cp = try hex4()
                    if (0xD800...0xDBFF).contains(cp), i + 6 <= b.count, b[i] == UInt8(ascii: "\\"), b[i + 1] == UInt8(ascii: "u") {
                        i += 2
                        let lo = try hex4()
                        if (0xDC00...0xDFFF).contains(lo) { cp = 0x10000 + ((cp - 0xD800) << 10) + (lo - 0xDC00) }
                        else { cp = 0xFFFD }
                    } else if (0xD800...0xDFFF).contains(cp) { cp = 0xFFFD }
                    let scalar = UnicodeScalar(cp) ?? UnicodeScalar(0xFFFD)!
                    bytes.append(contentsOf: Array(String(Character(scalar)).utf8))
                default: throw JSONError.syntax("invalid escape", i - 1)
                }
            } else {
                bytes.append(c); i += 1
            }
        }
        return String(decoding: bytes, as: UTF8.self)
    }

    mutating func number() throws -> JSON {
        let start = i
        if i < b.count, b[i] == UInt8(ascii: "-") { i += 1 }
        func digits() -> Int { let s = i; while i < b.count, b[i] >= 0x30, b[i] <= 0x39 { i += 1 }; return i - s }
        guard digits() > 0 else { i = start; throw JSONError.syntax("'\(peekChar)' is an invalid start of a value", i) }
        if i < b.count, b[i] == UInt8(ascii: ".") { i += 1; guard digits() > 0 else { throw JSONError.syntax("invalid number", i) } }
        if i < b.count, b[i] == UInt8(ascii: "e") || b[i] == UInt8(ascii: "E") {
            i += 1
            if i < b.count, b[i] == UInt8(ascii: "+") || b[i] == UInt8(ascii: "-") { i += 1 }
            guard digits() > 0 else { throw JSONError.syntax("invalid number", i) }
        }
        let s = String(decoding: b[start..<i], as: UTF8.self)
        guard let d = Double(s) else { throw JSONError.syntax("invalid number", start) }
        return .number(d)
    }
}
