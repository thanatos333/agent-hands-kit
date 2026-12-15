#if os(macOS)
import Foundation
import AppKit
import ApplicationServices
import CoreGraphics
import AgentCore

/// `desktop-agent permissions [--prompt]`: what TCC has granted to this binary (and optionally ask).
func permissionsReport(prompt: Bool) -> JObject {
    var ax = AXIsProcessTrusted()
    var sr = CGPreflightScreenCaptureAccess()
    if prompt {
        if !ax { ax = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary) }
        if !sr { sr = CGRequestScreenCaptureAccess() }
    }
    return JObject([
        ("accessibility", .bool(ax)), ("screenRecording", .bool(sr)),
        ("executable", .string(Bundle.main.executablePath ?? CommandLine.arguments[0])),
        ("note", .string("permissions belong to this binary's code signature; after a rebuild signed with a different identity, grant them again (see README: signing)")),
    ])
}

private var lockFd: Int32 = -1
private var signalSources: [DispatchSourceSignal] = []

/// `desktop-agent serve`: one instance per port (lock file), token, HTTP server on 127.0.0.1, run loop.
func runServer(config: AgentConfig) -> Int32 {
    try? FileManager.default.createDirectory(atPath: config.baseDir, withIntermediateDirectories: true)
    let lockPath = (config.baseDir as NSString).appendingPathComponent(config.port == AgentConfig.defaultPort ? "serve.lock" : "serve-\(config.port).lock")
    lockFd = open(lockPath, O_CREAT | O_RDWR, 0o600)
    if lockFd < 0 || flock(lockFd, LOCK_EX | LOCK_NB) != 0 {
        FileHandle.standardError.write(Data("another desktop-agent is already serving port \(config.port); exiting\n".utf8))
        return 2
    }
    let backend = MacBackend()
    let agent = Agent(config: config, backend: backend)
    do { try agent.loadOrCreateToken() } catch {
        FileHandle.standardError.write(Data("cannot create token in \(config.baseDir): \(error)\n".utf8))
        return 1
    }
    let server = agent.makeServer()
    do { try server.start() } catch {
        agent.log("serve", "cannot listen", ok: false, error: "\(error)")
        FileHandle.standardError.write(Data("\(error)\n".utf8))
        return 1
    }
    let perms = permissionsReport(prompt: false)
    agent.log("serve", "started pid=\(getpid()) port=\(config.port) accessibility=\(perms["accessibility"]?.boolValue ?? false) screenRecording=\(perms["screenRecording"]?.boolValue ?? false)", ok: true)
    print("desktop-agent \(macAgentVersion) (protocol \(protocolVersion)) listening on 127.0.0.1:\(config.port); token: \(config.tokenPath)")
    if perms["accessibility"]?.boolValue != true || perms["screenRecording"]?.boolValue != true {
        print("warning: missing permissions \(perms.json.serialized()); run `desktop-agent permissions --prompt` (see README)")
    }
    let shutdown = {
        _ = backend.releaseAll()          // never leave a key or button held
        server.stop()
        agent.log("serve", "stopped", ok: true)
        exit(0)
    }
    agent.onStop = shutdown
    for sig in [SIGTERM, SIGINT, SIGHUP] {
        signal(sig, SIG_IGN)
        let s = DispatchSource.makeSignalSource(signal: sig, queue: .main)
        s.setEventHandler { shutdown() }
        s.resume()
        signalSources.append(s)
    }
    // A run loop on the main thread keeps NSWorkspace (frontmost app) and AppKit state current.
    _ = NSApplication.shared
    NSApp.setActivationPolicy(.prohibited)
    RunLoop.main.run()
    return 0
}
#endif
