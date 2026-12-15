import Foundation
#if canImport(Glibc)
import Glibc
#elseif canImport(Darwin)
import Darwin
#endif

/// Minimal HTTP/1.1 server bound to 127.0.0.1 only (like the Windows HttpListener prefix
/// http://127.0.0.1:PORT/). One thread per connection, Connection: close, any path, request body
/// with Content-Length or chunked transfer encoding.
public final class HTTPServer {
    public typealias Handler = (_ method: String, _ path: String, _ headers: [String: String], _ body: Data) -> (Int, Data)

    public let port: Int
    private let handler: Handler
    private var fd: Int32 = -1
    private var running = false
    public static let maxBody = 64 * 1024 * 1024

    public init(port: Int, handler: @escaping Handler) {
        self.port = port
        self.handler = handler
    }

    /// Binds and starts the accept loop on a background thread. Returns the bound port (useful with port 0).
    @discardableResult
    public func start() throws -> Int {
        #if canImport(Glibc)
        fd = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #else
        fd = socket(AF_INET, SOCK_STREAM, 0)
        #endif
        guard fd >= 0 else { throw OpError("socket() failed: errno \(errno)", type: "HttpListenerException") }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        var addr = sockaddr_in()
        #if canImport(Darwin)
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        #endif
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = in_port_t(UInt16(port).bigEndian)
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        let rc = withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard rc == 0 else {
            let e = errno
            close(fd); fd = -1
            throw OpError("cannot listen on 127.0.0.1:\(port) (errno \(e)\(e == EADDRINUSE ? ", address in use" : ""))", type: "HttpListenerException")
        }
        guard listen(fd, 64) == 0 else { throw OpError("listen() failed: errno \(errno)", type: "HttpListenerException") }
        var bound = sockaddr_in()
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        _ = withUnsafeMutablePointer(to: &bound) { p in p.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &len) } }
        running = true
        let listenFd = fd
        let t = Thread { [weak self] in self?.acceptLoop(listenFd) }
        t.name = "http"
        t.start()
        return Int(UInt16(bigEndian: bound.sin_port))
    }

    public func stop() {
        running = false
        if fd >= 0 {
            #if canImport(Glibc)
            shutdown(fd, Int32(SHUT_RDWR))
            #else
            shutdown(fd, SHUT_RDWR)
            #endif
            close(fd); fd = -1
        }
    }

    private func acceptLoop(_ listenFd: Int32) {
        while running {
            let c = accept(listenFd, nil, nil)
            if c < 0 { if !running { break }; continue }
            #if canImport(Darwin)
            var one: Int32 = 1
            setsockopt(c, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
            #endif
            let t = Thread { [weak self] in self?.serve(c) }
            t.start()
        }
    }

    private func serve(_ c: Int32) {
        defer { close(c) }
        var tv = timeval(tv_sec: 30, tv_usec: 0)
        setsockopt(c, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        var reader = SocketReader(fd: c)
        guard let head = reader.readHead() else { return }
        guard let req = HTTPServer.parseHead(head) else { send(c, status: 400, body: Data("bad request".utf8), contentType: "text/plain"); return }
        if req.headers["expect"]?.lowercased() == "100-continue" {
            send(c, raw: Data("HTTP/1.1 100 Continue\r\n\r\n".utf8))
        }
        var body = Data()
        if let te = req.headers["transfer-encoding"], te.lowercased().contains("chunked") {
            guard let b = reader.readChunked(max: HTTPServer.maxBody) else { send(c, status: 400, body: Data("bad chunked body".utf8), contentType: "text/plain"); return }
            body = b
        } else if let cl = req.headers["content-length"].flatMap({ Int($0.trimmingCharacters(in: .whitespaces)) }), cl > 0 {
            guard cl <= HTTPServer.maxBody, let b = reader.read(count: cl) else { send(c, status: 413, body: Data("body too large or truncated".utf8), contentType: "text/plain"); return }
            body = b
        }
        let (status, out) = handler(req.method, req.path, req.headers, body)
        send(c, status: status, body: out, contentType: "application/json; charset=utf-8")
    }

    public static func parseHead(_ head: String) -> (method: String, path: String, headers: [String: String])? {
        var lines = head.components(separatedBy: "\r\n")
        guard !lines.isEmpty else { return nil }
        let first = lines.removeFirst().split(separator: " ")
        guard first.count >= 2 else { return nil }
        var headers: [String: String] = [:]
        for l in lines where !l.isEmpty {
            guard let i = l.firstIndex(of: ":") else { continue }
            headers[l[..<i].trimmingCharacters(in: .whitespaces).lowercased()] = l[l.index(after: i)...].trimmingCharacters(in: .whitespaces)
        }
        return (String(first[0]), String(first[1]), headers)
    }

    static func reason(_ s: Int) -> String {
        switch s {
        case 200: return "OK"
        case 400: return "Bad Request"
        case 401: return "Unauthorized"
        case 413: return "Payload Too Large"
        default: return "Error"
        }
    }

    private func send(_ c: Int32, status: Int, body: Data, contentType: String) {
        var out = Data("HTTP/1.1 \(status) \(HTTPServer.reason(status))\r\nContent-Type: \(contentType)\r\nContent-Length: \(body.count)\r\nConnection: close\r\n\r\n".utf8)
        out.append(body)
        send(c, raw: out)
    }

    private func send(_ c: Int32, raw out: Data) {
        out.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
            var off = 0
            while off < raw.count {
                #if canImport(Glibc)
                let n = Glibc.send(c, raw.baseAddress! + off, raw.count - off, Int32(MSG_NOSIGNAL))
                #else
                let n = Darwin.send(c, raw.baseAddress! + off, raw.count - off, 0)
                #endif
                if n <= 0 { break }
                off += n
            }
        }
    }
}

struct SocketReader {
    let fd: Int32
    var buf = [UInt8]()

    init(fd: Int32) { self.fd = fd }

    mutating func fill() -> Bool {
        var tmp = [UInt8](repeating: 0, count: 65536)
        let n = recv(fd, &tmp, tmp.count, 0)
        if n <= 0 { return false }
        buf.append(contentsOf: tmp[0..<n])
        return true
    }

    func find(_ pat: [UInt8]) -> Int? {
        guard buf.count >= pat.count else { return nil }
        var i = 0
        while i <= buf.count - pat.count {
            if buf[i] == pat[0] {
                var ok = true
                for j in 1..<pat.count where buf[i + j] != pat[j] { ok = false; break }
                if ok { return i }
            }
            i += 1
        }
        return nil
    }

    mutating func readHead() -> String? {
        while true {
            if let r = find([13, 10, 13, 10]) {
                let head = String(decoding: buf[0..<r], as: UTF8.self)
                buf.removeFirst(r + 4)
                return head
            }
            if buf.count > 64 * 1024 || !fill() { return nil }
        }
    }

    mutating func read(count: Int) -> Data? {
        while buf.count < count { if !fill() { return nil } }
        let d = Data(buf[0..<count])
        buf.removeFirst(count)
        return d
    }

    mutating func readLine() -> String? {
        while true {
            if let r = find([13, 10]) {
                let s = String(decoding: buf[0..<r], as: UTF8.self)
                buf.removeFirst(r + 2)
                return s
            }
            if !fill() { return nil }
        }
    }

    mutating func readChunked(max: Int) -> Data? {
        var out = Data()
        while true {
            guard let line = readLine() else { return nil }
            let sizeStr = line.split(separator: ";").first.map(String.init) ?? ""
            guard let size = Int(sizeStr.trimmingCharacters(in: .whitespaces), radix: 16) else { return nil }
            if size == 0 { _ = readLine(); return out }
            guard out.count + size <= max, let chunk = read(count: size) else { return nil }
            out.append(chunk)
            _ = readLine()
        }
    }
}

extension Agent {
    /// Wires the agent to an HTTP server (any method and path, like the Windows prefix listener).
    public func makeServer() -> HTTPServer {
        HTTPServer(port: config.port) { [weak self] _, _, headers, body in
            guard let self = self else { return (500, Data()) }
            let (status, payload) = self.handle(tokenHeader: headers["x-token"], body: body)
            return (status, Data(payload.json.serialized().utf8))
        }
    }
}
