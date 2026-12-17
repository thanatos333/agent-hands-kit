import XCTest
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import AgentCore

final class JSONTests: XCTestCase {
    func testRoundTripKeepsOrderAndEscapes() throws {
        let src = #"{"b":1,"a":[true,false,null,-2.5,"x\"y\\z\n\u00e9\ud83d\ude00"],"c":{}}"#
        let v = try JSON.parse(src)
        XCTAssertEqual(v.objectValue?.keys, ["b", "a", "c"])
        XCTAssertEqual(v["a"]?.arrayValue?[4].stringValue, "x\"y\\z\né😀")
        let again = try JSON.parse(v.serialized())
        XCTAssertEqual(v, again)
        XCTAssertEqual(JSON.int(3).serialized(), "3")
        XCTAssertEqual(JSON.num(0.25).serialized(), "0.25")
    }

    func testBadJSONIsRejected() {
        XCTAssertThrowsError(try JSON.parse("{\"a\":}"))
        XCTAssertThrowsError(try JSON.parse("{} x"))
        XCTAssertThrowsError(try JSON.parse(""))
    }

    func testIntValueOnlyForIntegralNumbers() throws {
        XCTAssertEqual(try JSON.parse("5").intValue, 5)
        XCTAssertNil(try JSON.parse("5.5").intValue)
        XCTAssertNil(try JSON.parse("\"5\"").intValue)
    }
}

final class EnvelopeTests: XCTestCase {
    func testTokenIsCreatedAnd401WithoutIt() throws {
        let (agent, _, dir) = makeAgent()
        XCTAssertEqual(agent.token.count, 48)
        let onDisk = try String(contentsOfFile: dir + "/token.txt", encoding: .utf8)
        XCTAssertEqual(onDisk, agent.token)
        let r = agent.handle(tokenHeader: "wrong", body: Data(#"{"action":"ping"}"#.utf8))
        XCTAssertEqual(r.status, 401)
        XCTAssertEqual(r.payload["ok"], .bool(false))
        XCTAssertEqual(r.payload["error"], .string("unauthorized: missing or bad token"))
        XCTAssertEqual(agent.handle(tokenHeader: nil, body: Data()).status, 401)
    }

    func testExistingTokenIsReused() throws {
        let dir = NSTemporaryDirectory() + "ahk-tok-" + UUID().uuidString
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        try "0123456789abcdef0123\n".write(toFile: dir + "/token.txt", atomically: true, encoding: .utf8)
        let a = Agent(config: AgentConfig(port: 0, baseDir: dir), backend: FakeBackend())
        XCTAssertEqual(try a.loadOrCreateToken(), "0123456789abcdef0123")
    }

    func testPingAndStatus() {
        let (agent, _, _) = makeAgent()
        let p = agent.call(#"{"action":"ping"}"#)
        XCTAssertEqual(p["ok"], .bool(true))
        XCTAssertEqual(p["data"]?["pong"], .bool(true))
        XCTAssertNil(p["data"]?["fg"], "meta actions carry no fg digest")
        let s = agent.call(#"{"action":"status"}"#)["data"]!
        XCTAssertEqual(s["serverVersion"], .string("1.7.2"))
        XCTAssertEqual(s["platform"], .string("macos"))
        XCTAssertEqual(s["elevated"], .bool(false))
        XCTAssertEqual(s["permissions"]?["accessibility"], .bool(true))
        XCTAssertEqual(s["permissions"]?["screenRecording"], .bool(false))
        for k in ["baseDir", "logDir", "shotsDir", "pid", "sessionId", "user", "locked", "inputDesktop", "idleSeconds",
                  "stopFilePresent", "snapshotCacheHwnd", "workingSetMB", "privateMemoryMB", "startedWithToken"] {
            XCTAssertNotNil(s[k], "status lacks \(k)")
        }
    }

    func testUnknownActionErrorShape() {
        let (agent, _, _) = makeAgent()
        let r = agent.call(#"{"action":"frobnicate"}"#)
        XCTAssertEqual(r["ok"], .bool(false))
        XCTAssertEqual(r["error"], .string("InvalidOperationException: unknown action 'frobnicate'"))
        XCTAssertEqual(r["next"], .string("capabilities --command \"frobnicate\""))
        XCTAssertNil(r["code"])
    }

    func testDeltaSnapshotOptionsAreRefusedNotIgnored() {
        // REVIEW.md mid 10: the Windows delta options must fail loudly here, not return a plain snapshot.
        let (agent, _, _) = makeAgent()
        for extra in [#""deltaSession":"job7""#, #""since":7"#, #""waitChangeMs":3000"#, #""resetDelta":true"#] {
            let r = agent.call("{\"action\":\"snapshot\"," + extra + "}")
            XCTAssertEqual(r["ok"], .bool(false), extra)
            XCTAssertEqual(r["code"], .string("NOT_SUPPORTED_ON_MACOS"), extra)
        }
    }

    func testCodedErrorShape() {
        let (agent, _, _) = makeAgent()
        let r = agent.call(#"{"action":"focus","window":"Notes"}"#)
        XCTAssertEqual(r["ok"], .bool(false))
        XCTAssertEqual(r["code"], .string("WINDOW_AMBIGUOUS"))
        XCTAssertTrue(r["error"]!.stringValue!.hasPrefix("AgentError: window selector 'Notes' is ambiguous"))
        XCTAssertEqual(r["hint"], .string("use the numeric hwnd of the one you mean"))
        XCTAssertEqual(r["next"], r["hint"])
        XCTAssertEqual(r["see"], .string("capabilities --code WINDOW_AMBIGUOUS"))
    }

    func testMissingParameterAndWrongType() {
        let (agent, _, _) = makeAgent()
        XCTAssertEqual(agent.call(#"{"action":"key"}"#)["error"], .string("InvalidOperationException: missing parameter 'chord'"))
        let r = agent.call(#"{"action":"drag","x1":"1","y1":2,"x2":3,"y2":4}"#)
        XCTAssertTrue(r["error"]!.stringValue!.hasPrefix("InvalidOperationException: An element of type 'String'"))
    }

    func testStopFileRefusesAllButReadOnly() throws {
        let (agent, _, dir) = makeAgent()
        try "".write(toFile: dir + "/STOP", atomically: true, encoding: .utf8)
        XCTAssertEqual(agent.call(#"{"action":"status"}"#)["ok"], .bool(true))
        let r = agent.call(#"{"action":"windows"}"#)
        XCTAssertEqual(r["ok"], .bool(false))
        XCTAssertEqual(r["error"], .string("agent is stopped (STOP file present). Remove the STOP file to resume."))
    }

    func testDesktopActionsCarryElapsedAndFg() {
        let (agent, _, _) = makeAgent()
        let d = agent.call(#"{"action":"windows"}"#)["data"]!
        XCTAssertNotNil(d["elapsedMs"]?.intValue)
        XCTAssertEqual(d["fg"]?["hwnd"], .int(101))
        XCTAssertEqual(d["fg"]?["process"], .string("TextEdit"))
        XCTAssertEqual(d["windows"]?.arrayValue?.count, 3)
        XCTAssertEqual(d["windows"]?.arrayValue?[0]["client"], .ints([100, 136, 800, 544]))
        let f = agent.call(#"{"action":"windows","process":"notes","title":"work"}"#)["data"]!
        XCTAssertEqual(f["windows"]?.arrayValue?.count, 1)
    }

    func testLockedDesktopIsRefused() {
        let fake = FakeBackend(); fake.locked = true
        let (agent, _, _) = makeAgent(fake)
        let r = agent.call(#"{"action":"key","chord":"enter"}"#)
        XCTAssertTrue(r["error"]!.stringValue!.contains("desktop is locked or on the secure desktop"))
    }

    func testLogLineWritten() throws {
        let (agent, _, dir) = makeAgent()
        _ = agent.call(#"{"action":"windows"}"#)
        let files = try FileManager.default.contentsOfDirectory(atPath: dir + "/logs")
        XCTAssertEqual(files.count, 1)
        let line = try String(contentsOfFile: dir + "/logs/" + files[0], encoding: .utf8)
        XCTAssertTrue(line.contains("\"action\":\"windows\""))
    }
}

final class LeaseTests: XCTestCase {
    func testAutoLeaseBlocksOtherOwnerThenExplicitAcquirePreemptsIt() {
        let (agent, _, _) = makeAgent()
        XCTAssertEqual(agent.call(#"{"action":"key","chord":"a","owner":"alice"}"#)["ok"], .bool(true))
        let r = agent.call(#"{"action":"key","chord":"a","owner":"bob"}"#)
        XCTAssertEqual(r["code"], .string("DESKTOP_LEASED"))
        XCTAssertEqual(r["detail"]?["holder"], .string("alice"))
        XCTAssertEqual(r["detail"]?["you"], .string("bob"))
        let left = r["detail"]?["secondsLeft"]?.intValue ?? -1
        XCTAssertTrue(left >= 18 && left <= 20, "auto lease is ~20 s, got \(left)")
        // read-only actions are never blocked
        XCTAssertEqual(agent.call(#"{"action":"windows","owner":"bob"}"#)["ok"], .bool(true))
        // an explicit acquire preempts an auto lease
        let acq = agent.call(#"{"action":"lease-acquire","owner":"bob","ttl":60}"#)["data"]!
        XCTAssertEqual(acq["acquired"], .bool(true))
        XCTAssertEqual(acq["ttlSec"], .int(60))
        XCTAssertEqual(agent.call(#"{"action":"key","chord":"a","owner":"alice"}"#)["code"], .string("DESKTOP_LEASED"))
        // but not another explicit one
        let acq2 = agent.call(#"{"action":"lease-acquire","owner":"alice"}"#)["data"]!
        XCTAssertEqual(acq2["acquired"], .bool(false))
        XCTAssertEqual(acq2["heldBy"], .string("bob"))
        XCTAssertEqual(acq2["explicit"], .bool(true))
        let st = agent.call(#"{"action":"lease-status"}"#)["data"]!
        XCTAssertEqual(st["held"], .bool(true)); XCTAssertEqual(st["owner"], .string("bob"))
        XCTAssertEqual(agent.call(#"{"action":"lease-release","owner":"alice"}"#)["data"]?["released"], .bool(false))
        XCTAssertEqual(agent.call(#"{"action":"lease-release","owner":"alice","force":true}"#)["data"]?["released"], .bool(true))
        XCTAssertEqual(agent.call(#"{"action":"lease-status"}"#)["data"]?["held"], .bool(false))
    }

    func testDefaultOwnerAndTtlClamp() {
        let (agent, _, _) = makeAgent()
        let a = agent.call(#"{"action":"lease-acquire","ttl":1}"#)["data"]!
        XCTAssertEqual(a["owner"], .string("default")); XCTAssertEqual(a["ttlSec"], .int(5))
    }

    func testHwndBinding() {
        let (agent, fake, _) = makeAgent()
        let r = agent.call(#"{"action":"key","chord":"a","hwnd":202}"#)
        XCTAssertEqual(r["code"], .string("WINDOW_NOT_FOREGROUND"))
        XCTAssertFalse(fake.calls.contains { $0.hasPrefix("key") }, "no input may be sent")
        XCTAssertEqual(agent.call(#"{"action":"key","chord":"a","hwnd":101}"#)["ok"], .bool(true))
    }
}

final class InputTests: XCTestCase {
    func testClickSequenceAndCount() {
        let (agent, fake, _) = makeAgent()
        let d = agent.call(#"{"action":"click","x":10,"y":20,"count":2}"#)["data"]!
        XCTAssertEqual(d["how"], .string("coordinate")); XCTAssertEqual(d["count"], .int(2)); XCTAssertEqual(d["button"], .string("left"))
        XCTAssertEqual(fake.calls, ["move 10,20", "left down 1", "left up 1", "left down 2", "left up 2"])
    }

    func testClickNeedsCoordinates() {
        let (agent, _, _) = makeAgent()
        XCTAssertEqual(agent.call(#"{"action":"click"}"#)["error"], .string("InvalidOperationException: click needs 'element' or 'x'+'y'"))
    }

    func testImageCoordinateAndAnchorClick() {
        let (agent, fake, _) = makeAgent()
        let d = agent.call(#"{"action":"click","ix":720,"iy":450,"imgW":1440,"imgH":900}"#)["data"]!
        XCTAssertEqual(d["x"], .int(1440)); XCTAssertEqual(d["y"], .int(900))
        fake.calls.removeAll()
        let a = agent.call(#"{"action":"click","anchorWindow":"Untitled","relX":-10,"relY":5,"button":"right"}"#)["data"]!
        XCTAssertEqual(a["x"], .int(890)); XCTAssertEqual(a["y"], .int(85))
        XCTAssertEqual(fake.calls[1], "right down 1")
    }

    func testDragAndScroll() {
        let (agent, fake, _) = makeAgent()
        XCTAssertEqual(agent.call(#"{"action":"drag","x1":0,"y1":0,"x2":160,"y2":16}"#)["data"]?["dragged"], .bool(true))
        XCTAssertEqual(fake.calls.first, "move 0,0")
        XCTAssertEqual(fake.calls[1], "left down 1")
        XCTAssertEqual(fake.calls.last, "left up 1")
        XCTAssertEqual(fake.calls.filter { $0.hasPrefix("move") }.count, 17)
        fake.calls.removeAll()
        XCTAssertEqual(agent.call(#"{"action":"scroll","x":5,"y":6}"#)["data"]?["scrolled"], .bool(true))
        XCTAssertEqual(fake.calls, ["move 5,6", "wheel -360"])
    }

    func testMoveVariants() {
        let (agent, fake, _) = makeAgent()
        XCTAssertEqual(agent.call(#"{"action":"move","x":3,"y":4}"#)["data"]?["moved"], .bool(true))
        XCTAssertEqual(agent.call(#"{"action":"move","x":3,"y":4,"relative":true}"#)["data"]?["moved"], .string("relative"))
        XCTAssertEqual(agent.call(#"{"action":"move","x":3,"y":4,"steps":3}"#)["code"], .string("BAD_ARGUMENT"))
        fake.calls.removeAll()
        let d = agent.call(#"{"action":"move","x":10,"y":-10,"relative":true,"steps":4,"intervalMs":0}"#)["data"]!
        XCTAssertEqual(d["steps"], .int(4))
        XCTAssertEqual(fake.calls, ["rel 3,-3", "rel 2,-2", "rel 3,-3", "rel 2,-2"])
        XCTAssertEqual(agent.call(#"{"action":"move","x":1,"y":1,"relative":true,"steps":1001}"#)["error"],
                       .string("AgentError: --steps must be 1..1000 (got 1001)"))
    }

    func testMouseStream() {
        let (agent, fake, _) = makeAgent()
        let d = agent.call(#"{"action":"mouse-stream","dx":10,"dy":0,"step":4,"intervalMs":0,"button":"right","preMs":0,"postMs":0}"#)["data"]!
        XCTAssertEqual(d["streamed"], .bool(true)); XCTAssertEqual(d["events"], .int(3)); XCTAssertEqual(d["dx"], .int(10))
        XCTAssertEqual(d["button"], .string("right"))
        XCTAssertEqual(fake.calls, ["right down 1", "rel 3,0", "rel 4,0", "rel 3,0", "right up 1"])
        let bad = agent.call(#"{"action":"mouse-stream","dx":0,"dy":0}"#)
        XCTAssertEqual(bad["code"], .string("BAD_ARGUMENT"))
        XCTAssertEqual(bad["error"], .string("AgentError: nothing to do: dx and dy are 0 and no --button"))
        XCTAssertEqual(bad["hint"], .string("capabilities --command mouse-stream"))
        let none = agent.call(#"{"action":"mouse-stream","dx":8,"dy":8}"#)["data"]!
        XCTAssertEqual(none["preMs"], .int(0)); XCTAssertEqual(none["postMs"], .int(0))
    }

    func testKeysAndChords() {
        let (agent, fake, _) = makeAgent()
        XCTAssertEqual(agent.call(#"{"action":"key","chord":"ctrl+shift+t"}"#)["data"]?["pressed"], .string("ctrl+shift+t"))
        XCTAssertEqual(fake.calls, ["key 0x3b down", "key 0x38 down", "key 0x11 down", "key 0x11 up", "key 0x38 up", "key 0x3b up"])
        XCTAssertEqual(agent.call(#"{"action":"key","chord":"ctrl+nope"}"#)["error"], .string("InvalidOperationException: unknown key name 'nope'"))
        fake.calls.removeAll()
        let h = agent.call(#"{"action":"hold","key":"scan:0x11","ms":5}"#)["data"]!
        XCTAssertEqual(h["held"], .string("scan:0x11")); XCTAssertEqual(h["requestedMs"], .int(5))
        XCTAssertEqual(fake.calls, ["key 0xd down", "key 0xd up"])
        XCTAssertEqual(agent.call(#"{"action":"hold","key":"a","ms":0}"#)["error"], .string("InvalidOperationException: hold 'ms' must be 1..60000"))
        XCTAssertEqual(agent.call(#"{"action":"keydown","key":"vk:0x41"}"#)["data"]?["down"], .string("vk:0x41"))
        XCTAssertEqual(fake.calls.last, "key 0x0 down")
    }

    func testTypeAndLaunch() {
        let (agent, _, _) = makeAgent()
        XCTAssertEqual(agent.call(#"{"action":"type","text":"héllo😀"}"#)["data"]?["typedChars"], .int(7))
        let l = agent.call(#"{"action":"launch","app":"TextEdit"}"#)["data"]!
        XCTAssertEqual(l["pid"], .int(4242)); XCTAssertEqual(l["app"], .string("TextEdit"))
    }

    func testNotSupportedIsCoded() {
        let (agent, _, _) = makeAgent()
        let r = agent.call(#"{"action":"pen-down","x":1,"y":1}"#)
        XCTAssertEqual(r["code"], .string("NOT_SUPPORTED_ON_MACOS"))
    }
}

final class PasteTests: XCTestCase {
    func testPasteVerifiedPressesCmdV() {
        let (agent, fake, _) = makeAgent()
        let d = agent.call(#"{"action":"paste","text":"こんにちは","verify":"strict"}"#)["data"]!
        XCTAssertEqual(d["pasted"], .bool(true)); XCTAssertEqual(d["verified"], .bool(true))
        XCTAssertEqual(d["method"], .string("paste")); XCTAssertEqual(d["chars"], .int(5))
        XCTAssertEqual(d["readback"]?["kind"], .string("exact"))
        XCTAssertEqual(d["settle"]?["free"], .bool(true))
        XCTAssertEqual(fake.calls.filter { $0.hasPrefix("key") }, ["key 0x37 down", "key 0x9 down", "key 0x9 up", "key 0x37 up"])
    }

    func testPasteMismatchRefusesAndFallbackTypes() {
        let fake = FakeBackend(); fake.clipboardReadOverride = "something else"
        let (agent, _, _) = makeAgent(fake)
        let r = agent.call(#"{"action":"paste","text":"hello"}"#)
        XCTAssertEqual(r["code"], .string("PASTE_READBACK_MISMATCH"))
        XCTAssertEqual(r["detail"]?["kind"], .string("different"))
        XCTAssertFalse(fake.calls.contains { $0.hasPrefix("key") })
        let t = agent.call(#"{"action":"paste","text":"hello","fallback":"type"}"#)["data"]!
        XCTAssertEqual(t["typed"], .bool(true)); XCTAssertEqual(t["fallbackReason"], .string("different"))
        XCTAssertEqual(agent.call(#"{"action":"paste","text":"x","verify":"maybe"}"#)["code"], .string("BAD_ARGUMENT"))
    }

    func testLenientAcceptsLineEndingDifference() {
        let fake = FakeBackend(); fake.clipboardReadOverride = "a\nb"
        let (agent, _, _) = makeAgent(fake)
        XCTAssertEqual(agent.call(#"{"action":"paste","text":"a\r\nb"}"#)["code"], .string("PASTE_READBACK_MISMATCH"))
        let d = agent.call(#"{"action":"paste","text":"a\r\nb","verify":"lenient"}"#)["data"]!
        XCTAssertEqual(d["pasted"], .bool(true)); XCTAssertEqual(d["readback"]?["kind"], .string("normalized"))
        XCTAssertNotNil(d["warning"])
    }
}

final class ScreenshotTests: XCTestCase {
    func testInlineJpegLikeTheMcpWrapper() {
        let (agent, fake, _) = makeAgent()
        let d = agent.call(#"{"action":"screenshot","scale":0.5,"format":"jpeg","quality":70,"inline":true}"#)["data"]!
        XCTAssertEqual(d["scope"], .string("full"))
        XCTAssertEqual(d["format"], .string("jpg")); XCTAssertEqual(d["mime"], .string("image/jpeg"))
        XCTAssertEqual(d["width"], .int(1440)); XCTAssertEqual(d["height"], .int(900))
        XCTAssertEqual(d["srcWidth"], .int(2880))
        XCTAssertNotNil(d["image"]?.stringValue); XCTAssertEqual(d["imageBytes"], .int(16))
        XCTAssertNil(d["path"], "inline without save writes no file")
        XCTAssertEqual(fake.lastCapture?.quality, 70)
    }

    func testDefaultSavesPng() throws {
        let (agent, _, _) = makeAgent()
        let d = agent.call(#"{"action":"screenshot","rect":[10,20,30,40]}"#)["data"]!
        XCTAssertEqual(d["scope"], .string("rect")); XCTAssertEqual(d["format"], .string("png"))
        let path = d["path"]!.stringValue!
        XCTAssertTrue(path.hasSuffix(".png")); XCTAssertTrue(FileManager.default.fileExists(atPath: path))
        XCTAssertNil(d["image"])
    }

    func testOversizeInlineFallsBackToFile() {
        let fake = FakeBackend(); fake.bigImage = true
        let (agent, _, _) = makeAgent(fake)
        let d = agent.call(#"{"action":"screenshot","inline":true}"#)["data"]!
        XCTAssertNil(d["image"]); XCTAssertNotNil(d["path"]); XCTAssertNotNil(d["warning"])
    }

    func testBadArguments() {
        let (agent, _, _) = makeAgent()
        XCTAssertEqual(agent.call(#"{"action":"screenshot","inline":false,"save":false}"#)["code"], .string("BAD_ARGUMENT"))
        XCTAssertEqual(agent.call(#"{"action":"screenshot","scale":2}"#)["error"], .string("InvalidOperationException: scale must be in (0, 1]"))
        XCTAssertEqual(agent.call(#"{"action":"screenshot","window":"Work"}"#)["error"],
                       .string("InvalidOperationException: window 'Notes — Work' is minimized; focus it first"))
    }
}

final class StepTests: XCTestCase {
    func testMcpClickStep() {
        let (agent, fake, _) = makeAgent()
        let r = agent.call(#"{"action":"step","steps":[{"do":"click","x":5,"y":6}],"inline":true,"scale":0.5}"#)
        XCTAssertEqual(r["ok"], .bool(true))
        let d = r["data"]!
        XCTAssertEqual(d["sequence"]?["executed"], .int(1))
        XCTAssertEqual(d["settle"]?["mode"], .string("stable")); XCTAssertEqual(d["settle"]?["stable"], .bool(true))
        XCTAssertEqual(d["shot"]?["format"], .string("jpg")); XCTAssertNotNil(d["shot"]?["image"]?.stringValue)
        XCTAssertEqual(d["shot"]?["width"], .int(1440))
        XCTAssertEqual(Array(fake.calls.prefix(3)), ["move 5,6", "left down 1", "left up 1"])
    }

    func testDelayIsWaitedBeforeItsStep() {
        let (agent, fake, _) = makeAgent()
        var waits: [String] = []
        agent.sleepMs = { ms in waits.append("wait \(Int(ms)) after \(fake.calls.count) calls") }
        _ = agent.call(#"{"action":"step","settle":false,"steps":[{"do":"keydown","key":"w"},{"do":"keyup","key":"w","delay":300}]}"#)
        XCTAssertEqual(waits, ["wait 300 after 1 calls"], "the keyup's delay runs after the keydown, before the keyup")
        XCTAssertEqual(fake.calls, ["key 0xd down", "key 0xd up"])
    }

    func testKeyChordStepAndMouseStreamStep() {
        let (agent, fake, _) = makeAgent()
        let d = agent.call(#"{"action":"step","settle":{"ms":0},"steps":[{"do":"key","chord":"ctrl+l"},{"do":"mouse-stream","dx":8,"dy":0,"step":8,"button":"left","preMs":0,"postMs":0}]}"#)["data"]!
        XCTAssertEqual(d["sequence"]?["executed"], .int(2))
        XCTAssertEqual(d["settle"]?["mode"], .string("fixed"))
        XCTAssertTrue(fake.calls.contains("rel 8,0"))
        XCTAssertEqual(fake.calls.last, "left up 1")
    }

    func testFailedStepStillReturnsShotAndCodes() {
        let (agent, _, _) = makeAgent()
        let r = agent.call(#"{"action":"step","steps":[{"do":"right_click","x":1,"y":2}]}"#)
        XCTAssertEqual(r["ok"], .bool(true), "a failed step is reported inside data, like Windows")
        let d = r["data"]!
        XCTAssertEqual(d["code"], .string("STEP_FAILED"))
        XCTAssertEqual(d["failedAt"], .int(0))
        XCTAssertEqual(d["error"], .string("unknown action 'right_click'"))
        XCTAssertEqual(d["settle"]?["mode"], .string("skipped"))
        XCTAssertNotNil(d["shot"]?["image"])
        XCTAssertEqual(d["sequence"]?["steps"]?.arrayValue?.first?["ok"], .bool(false))
    }

    func testForbiddenAndWaitSteps() {
        let (agent, _, _) = makeAgent()
        let d = agent.call(#"{"action":"step","steps":[{"do":"status"}]}"#)["data"]!
        XCTAssertEqual(d["error"], .string("action 'status' is not allowed inside a sequence"))
        let w = agent.call(#"{"action":"step","steps":[{"do":"wait","ms":100}]}"#)["data"]!
        XCTAssertEqual(w["error"], .string("unknown action 'wait'"))
    }

    func testStepOptionValidation() {
        let (agent, _, _) = makeAgent()
        let r = agent.call(#"{"action":"step","shot":{"scale":0}}"#)
        XCTAssertEqual(r["code"], .string("BAD_ARGUMENT")); XCTAssertEqual(r["error"], .string("AgentError: shot.scale must be a number in (0, 1]"))
        XCTAssertEqual(agent.call(#"{"action":"step","settle":{"ms":5,"stableMs":100}}"#)["code"], .string("BAD_ARGUMENT"))
        XCTAssertEqual(agent.call(#"{"action":"step","steps":{}}"#)["code"], .string("BAD_ARGUMENT"))
        let ok = agent.call(#"{"action":"step","shot":{"rect":"0,0,100,50","format":"png","inline":false}}"#)["data"]!
        XCTAssertEqual(ok["shot"]?["scope"], .string("rect")); XCTAssertEqual(ok["shot"]?["format"], .string("png"))
        XCTAssertNotNil(ok["shot"]?["path"]); XCTAssertNil(ok["shot"]?["image"])
    }

    func testUnstableSettleIsNotAnError() {
        let fake = FakeBackend(); fake.animate = true
        let (agent, _, _) = makeAgent(fake)
        let d = agent.call(#"{"action":"step","settle":{"stableMs":50,"timeoutMs":100,"rect":[0,0,2,2]}}"#)["data"]!
        XCTAssertEqual(d["settle"]?["stable"], .bool(false))
        XCTAssertNotNil(d["settle"]?["note"])
    }

    func testVerboseSequenceAndExpect() {
        let (agent, _, _) = makeAgent()
        let d = agent.call(#"{"action":"step","verbose":true,"settle":false,"steps":[{"do":"key","chord":"enter","expect":{"uiaText":"Save"}}]}"#)["data"]!
        XCTAssertEqual(d["sequence"]?["steps"]?.arrayValue?.count, 1)
        let f = agent.call(#"{"action":"step","settle":false,"steps":[{"do":"key","chord":"enter","expect":{"window":"Nope"},"expectTimeoutMs":0}]}"#)["data"]!
        XCTAssertEqual(f["code"], .string("EXPECT_FAILED"))
    }
}

final class SequenceTests: XCTestCase {
    func testQuietSequence() {
        let (agent, _, _) = makeAgent()
        let d = agent.call(#"{"action":"sequence","quiet":true,"receipt":false,"steps":[{"do":"move","x":1,"y":1},{"do":"click","x":2,"y":2}]}"#)["data"]!
        XCTAssertEqual(d["ok"], .bool(true)); XCTAssertEqual(d["executed"], .int(2)); XCTAssertNotNil(d["totalMs"])
        XCTAssertNil(d["steps"])
    }

    func testReceiptAndDryRun() {
        let (agent, fake, _) = makeAgent()
        let d = agent.call(#"{"action":"sequence","steps":[{"do":"click","x":100,"y":100},{"do":"click","x":200,"y":150}]}"#)["data"]!
        XCTAssertEqual(d["receipt"]?["x"], .int(76)); XCTAssertEqual(d["receipt"]?["width"], .int(148))
        fake.calls.removeAll()
        let dr = agent.call(#"{"action":"sequence","dryRun":true,"steps":[{"do":"click","x":9,"y":9},{"do":"key","chord":"enter"}]}"#)["data"]!
        XCTAssertEqual(dr["dryRun"], .bool(true))
        XCTAssertEqual(fake.calls, ["move 9,9"])
        XCTAssertEqual(dr["steps"]?.arrayValue?[1]["note"], .string("skipped in dry-run"))
    }

    func testFailureReleasesHeldButtons() {
        let (agent, fake, _) = makeAgent()
        let d = agent.call(#"{"action":"sequence","steps":[{"do":"mouse-stream","button":"left","preMs":0,"postMs":0},{"do":"nope"}]}"#)["data"]!
        XCTAssertEqual(d["code"], .string("STEP_FAILED"))
        XCTAssertTrue(fake.heldButtons.isEmpty)
    }

    func testGuardHwnd() {
        let (agent, _, _) = makeAgent()
        let d = agent.call(#"{"action":"sequence","guardHwnd":202,"steps":[{"do":"key","chord":"a"}]}"#)["data"]!
        XCTAssertTrue(d["error"]!.stringValue!.hasPrefix("foreground stolen"))
    }

    func testCheckpointPixel() {
        let (agent, _, _) = makeAgent()
        let ok = agent.call(##"{"action":"sequence","steps":[{"do":"checkpoint","pixel":[1,1,"#000000"]}]}"##)["data"]!
        XCTAssertNil(ok["error"])
        let bad = agent.call(##"{"action":"sequence","steps":[{"do":"checkpoint","pixel":[1,1,"#FFFFFF"]}]}"##)["data"]!
        XCTAssertEqual(bad["code"], .string("CHECKPOINT_FAILED"))
    }
}

final class FocusAndSnapshotTests: XCTestCase {
    func testFocusStrict() {
        let (agent, fake, _) = makeAgent()
        let d = agent.call(#"{"action":"focus","window":"202","strict":true}"#)["data"]!
        XCTAssertEqual(d["foregroundNow"], .bool(true)); XCTAssertEqual(d["process"], .string("Notes"))
        fake.focusResult = false
        let r = agent.call(#"{"action":"focus","window":"Untitled","strict":true}"#)
        XCTAssertEqual(r["code"], .string("FOCUS_FAILED"))
        XCTAssertEqual(fake.calls.filter { $0 == "focus 101" }.count, 2, "one retry")
        XCTAssertEqual(agent.call(#"{"action":"focus","window":"999"}"#)["code"], .string("WINDOW_NOT_FOUND"))
    }

    func testSnapshotIdsPruningAndDiff() {
        let fake = FakeBackend()
        func node(_ t: String, _ n: String, _ pat: [String] = [], _ kids: [UINode] = []) -> UINode {
            let u = UINode(); u.type = t; u.name = n; u.patterns = pat; u.children = kids; u.rect = [0, 0, 10, 10]; u.handle = Box(n); return u
        }
        let ok = node("Button", "OK", ["invoke"])
        let cancel = node("Button", "Cancel", ["invoke"])
        let deco = node("Group", "", [], [node("Group", "")])
        let root = node("Window", "Dialog", [], [deco, ok, cancel])
        fake.tree = UITree(root: root, rawCount: 5, truncated: false, className: "AXWindow", processId: 500)
        let (agent, _, _) = makeAgent(fake)
        let d = agent.call(#"{"action":"snapshot"}"#)["data"]!
        let els = d["elements"]!.arrayValue!
        XCTAssertEqual(els.map { $0["n"]?.stringValue ?? "-" }, ["Dialog", "OK", "Cancel"])
        XCTAssertEqual(els[1]["id"], .string("e2")); XCTAssertEqual(els[1]["p"], .string("e1")); XCTAssertEqual(els[1]["d"], .int(1))
        XCTAssertEqual(els[1]["pat"], .array([.string("invoke")]))
        XCTAssertEqual(d["window"]?["keptElements"], .int(3)); XCTAssertEqual(d["window"]?["rawElements"], .int(5))
        // click by element id goes to the backend handle
        XCTAssertEqual(agent.call(#"{"action":"click","element":"e3"}"#)["data"]?["name"], .string("Cancel"))
        // diff: rename OK -> new path key (added) + old one removed; remove Cancel -> removed
        ok.name = "OK!"
        root.children = [deco, ok]
        let df = agent.call(#"{"action":"snapshot","diff":true}"#)["data"]!
        XCTAssertEqual(df["window"]?["diff"], .bool(true))
        XCTAssertEqual(df["elements"]?.arrayValue?.count, 1)
        XCTAssertEqual(df["removed"]?.arrayValue?.count, 2)
        XCTAssertEqual(agent.call(#"{"action":"click","element":"e99"}"#)["error"],
                       .string("InvalidOperationException: unknown element id 'e99' — take a snapshot first (IDs are refreshed by each snapshot)"))
    }

    func testSnapshotMaxTruncates() {
        let fake = FakeBackend()
        let root = UINode(); root.type = "Window"
        for i in 0..<10 { let b = UINode(); b.type = "Button"; b.name = "b\(i)"; b.patterns = ["invoke"]; root.children.append(b) }
        fake.tree = UITree(root: root, rawCount: 11, truncated: false, className: "", processId: 1)
        let (agent, _, _) = makeAgent(fake)
        let d = agent.call(#"{"action":"snapshot","max":4}"#)["data"]!
        XCTAssertEqual(d["elements"]?.arrayValue?.count, 4)
        XCTAssertEqual(d["window"]?["truncated"], .bool(true))
    }
}

final class LogicTests: XCTestCase {
    // Mirrors components/desktop-agent-tests (RelMove / MouseStream / StepSpec) of the Windows agent.
    func testRelMoveSplit() {
        let p = RelMove.split(10, -7, 3)
        XCTAssertEqual(p.map { $0.dx }.reduce(0, +), 10); XCTAssertEqual(p.map { $0.dy }.reduce(0, +), -7)
        let n = RelMove.split(-10, 7, 3)
        XCTAssertTrue(zip(p, n).allSatisfy { $0.0.dx == -$0.1.dx && $0.0.dy == -$0.1.dy }, "negative mirrors positive")
        XCTAssertNil(RelMove.validate(steps: 1000, intervalMs: 10))
        XCTAssertNotNil(RelMove.validate(steps: 1001, intervalMs: 0))
        XCTAssertEqual(RelMove.validate(steps: 101, intervalMs: 101), "--steps x --interval-ms would take 10100 ms; at most 10000 ms per move")
    }

    func testMouseStreamPlanAndLimits() {
        XCTAssertEqual(MouseStream.eventCount(10, 3, 4), 3)
        XCTAssertEqual(MouseStream.plan(0, 0, 4).count, 0)
        for (dx, dy, step) in [(100, -37, 4), (-1, 1, 1), (9999, 1, 7)] {
            let parts = MouseStream.plan(dx, dy, step)
            XCTAssertEqual(parts.map { $0.dx }.reduce(0, +), dx); XCTAssertEqual(parts.map { $0.dy }.reduce(0, +), dy)
            XCTAssertTrue(parts.allSatisfy { abs($0.dx) <= step && abs($0.dy) <= step })
        }
        XCTAssertEqual(MouseStream.validate(1, 1, 4, 8, "up", 50, 50), "--button must be none|left|right|middle (got 'up')")
        XCTAssertEqual(MouseStream.validate(25000, 0, 4, 0, "none", 0, 0), "dx/dy with --step 4 need 6250 events; at most 5000 (raise --step)")
        XCTAssertEqual(MouseStream.validate(4000, 0, 1, 4, "none", 0, 0), "the stream would take 15996 ms; at most 15000 ms (raise --step or lower --interval-ms)")
        XCTAssertNil(MouseStream.validate(0, 0, 4, 8, "left", 50, 50), "a button alone is a valid stream")
    }

    func testStepSpecDefaults() {
        let p = StepSpec.parse(JObject())
        XCTAssertNil(p.error)
        XCTAssertEqual(p.shot, ShotSpec(rect: nil, client: nil, window: nil, format: "jpg", quality: 80, scale: 0.5, inline: true, save: false))
        XCTAssertEqual(p.settle?.mode, "stable"); XCTAssertEqual(p.settle?.stableMs, 200); XCTAssertEqual(p.settle?.timeoutMs, 1000)
        XCTAssertEqual(StepSpec.parse(JObject([("settle", .int(250))])).settle?.ms, 250)
        XCTAssertEqual(StepSpec.parse(JObject([("settle", .int(20000))])).error, "settle (fixed ms) must be 0-10000")
        XCTAssertEqual(StepSpec.parse(JObject([("shot", .obj([("rect", .ints([0, 0, 1, 1])), ("window", .string("x"))]))])).error,
                       "shot: give only one of rect, client, window")
        XCTAssertEqual(StepSpec.parse(JObject([("shot", .obj([("inline", .bool(false)), ("save", .bool(false))]))])).error,
                       "shot.inline and shot.save are both false: nothing would be returned")
        XCTAssertEqual(StepSpec.parse(JObject([("shot", .obj([("format", .string("JPEG"))]))])).shot?.format, "jpg")
    }

    func testKeyMap() throws {
        XCTAssertEqual(try KeyMap.resolveToken("scan:0x1E"), KeyMap.Key(0x00))           // A
        XCTAssertEqual(try KeyMap.resolveToken("vk:0x0D"), KeyMap.Key(0x24))             // Enter
        XCTAssertEqual(try KeyMap.resolveToken("vk:65"), KeyMap.Key(0x00))               // 'A'
        XCTAssertEqual(try KeyMap.resolveToken("mac:0x24"), KeyMap.Key(0x24))
        XCTAssertEqual(try KeyMap.resolve("Ctrl").modifier, .control)
        XCTAssertEqual(try KeyMap.resolve("win").modifier, .command)
        XCTAssertThrowsError(try KeyMap.resolve("printscreen"))
        XCTAssertThrowsError(try KeyMap.parseChord(" + "))
    }
}

final class HTTPTests: XCTestCase {
    func post(_ port: Int, _ body: String, token: String?) throws -> (Int, JSON) {
        var req = URLRequest(url: URL(string: "http://127.0.0.1:\(port)/")!)
        req.httpMethod = "POST"
        req.httpBody = Data(body.utf8)
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if let t = token { req.setValue(t, forHTTPHeaderField: "X-Token") }
        let sem = DispatchSemaphore(value: 0)
        var result: (Int, JSON)? = nil
        var failure: Error? = nil
        URLSession.shared.dataTask(with: req) { data, resp, err in
            if let e = err { failure = e }
            else if let d = data, let r = resp as? HTTPURLResponse { result = (r.statusCode, (try? JSON.parse(data: d)) ?? .null) }
            sem.signal()
        }.resume()
        _ = sem.wait(timeout: .now() + 20)
        if let f = failure { throw f }
        return result ?? (0, .null)
    }

    func testLoopbackRoundTrip() throws {
        let (agent, _, _) = makeAgent()
        let server = agent.makeServer()
        let port = try server.start()
        defer { server.stop() }
        let (s1, j1) = try post(port, #"{"action":"ping"}"#, token: agent.token)
        XCTAssertEqual(s1, 200); XCTAssertEqual(j1["ok"], .bool(true)); XCTAssertEqual(j1["data"]?["pong"], .bool(true))
        let (s2, j2) = try post(port, #"{"action":"ping"}"#, token: "bad")
        XCTAssertEqual(s2, 401); XCTAssertEqual(j2["error"], .string("unauthorized: missing or bad token"))
        let big = String(repeating: "あ", count: 200_000)
        let (s3, j3) = try post(port, #"{"action":"paste","text":""# + big + #""}"#, token: agent.token)
        XCTAssertEqual(s3, 200); XCTAssertEqual(j3["data"]?["chars"], .int(200_000))
        let (_, j4) = try post(port, "not json", token: agent.token)
        XCTAssertEqual(j4["ok"], .bool(false))
        XCTAssertTrue(j4["error"]?.stringValue?.hasPrefix("JsonReaderException:") ?? false)
    }

    func testParseHead() {
        let h = HTTPServer.parseHead("POST / HTTP/1.1\r\nHost: x\r\nX-Token: abc\r\nContent-Length: 2")!
        XCTAssertEqual(h.method, "POST"); XCTAssertEqual(h.headers["x-token"], "abc"); XCTAssertEqual(h.headers["content-length"], "2")
    }
}
