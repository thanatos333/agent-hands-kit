import Foundation
import AgentCore

#if !os(macOS)
// Non-macOS builds (CI on Linux, for the protocol tests) only get a stub: the desktop needs macOS.
func runServer(config: AgentConfig) -> Int32 {
    FileHandle.standardError.write(Data("desktop-agent serve needs macOS (this build is for protocol tests only)\n".utf8))
    return 2
}
func permissionsReport(prompt: Bool) -> JObject {
    JObject([("platform", .string("unsupported"))])
}
#endif
