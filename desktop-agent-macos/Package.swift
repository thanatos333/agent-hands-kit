// swift-tools-version:5.9
// Agent Hands Kit - desktop-agent for macOS (protocol-compatible with the Windows desktop-agent 1.7.2).
// AgentCore is plain Foundation (it builds and its tests run on Linux too); the executable is macOS-only.
import PackageDescription

let package = Package(
    name: "desktop-agent-macos",
    platforms: [.macOS(.v13)],
    products: [
        .executable(name: "desktop-agent", targets: ["desktop-agent"]),
        .library(name: "AgentCore", targets: ["AgentCore"]),
    ],
    targets: [
        .target(name: "AgentCore", path: "Sources/AgentCore"),
        .executableTarget(
            name: "desktop-agent",
            dependencies: ["AgentCore"],
            path: "Sources/desktop-agent"
        ),
        .testTarget(name: "AgentCoreTests", dependencies: ["AgentCore"], path: "Tests/AgentCoreTests"),
    ]
)
