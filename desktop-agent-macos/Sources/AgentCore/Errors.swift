import Foundation

/// A failure with a stable machine-readable code (Windows: AgentError, v1.4).
/// Serialized as {"ok":false,"error":"AgentError: msg","code":..,"hint"?:..,"detail"?:..,"next":..,"see":..}.
public struct AgentError: Error {
    public let code: String
    public let message: String
    public let hint: String?
    public let detail: JObject?
    public init(_ code: String, _ message: String, hint: String? = nil, detail: JObject? = nil) {
        self.code = code; self.message = message; self.hint = hint; self.detail = detail
    }
}

/// An uncoded failure. `typeName` mirrors the .NET exception type the Windows server would
/// report (the error text is "<typeName>: <message>"), almost always InvalidOperationException.
public struct OpError: Error {
    public let typeName: String
    public let message: String
    public init(_ message: String, type: String = "InvalidOperationException") { self.typeName = type; self.message = message }
}

/// A sequence step failure with a code and the screen rect its check looked at (Windows: SequenceStepError).
public struct SequenceStepError: Error {
    public let code: String
    public let message: String
    public let rect: [Int]?
}

/// The "next" hints of the Windows error catalogue (Capabilities.cs), for codes this server can raise.
public enum ErrorCatalog {
    public static let next: [String: String] = [
        "WINDOW_NOT_FOREGROUND": "focus <hwnd> --strict, then retry the same command (to close a window: close <hwnd>)",
        "FOCUS_FAILED": "screenshot to see why (dialog? UAC? another app holding focus?); send no input meanwhile",
        "WINDOW_NOT_FOUND": "windows --process <name>, then use the numeric hwnd",
        "WINDOW_AMBIGUOUS": "windows --title <text>, then use the numeric hwnd",
        "WINDOW_MISMATCH": "windows (the hwnd may have been reused), then close the right one",
        "CLOSE_BLOCKED": "decide the dialog explicitly (never discard the user's work unasked), then close again",
        "CLOSE_FAILED": "status (elevated?); ask the user",
        "DESKTOP_LEASED": "lease status; wait and retry, or use the same --owner on all your calls",
        "PASTE_READBACK_UNREADABLE": "paste --fallback type <text>",
        "PASTE_CLIPBOARD_OVERWRITTEN": "paste --fallback type <text>",
        "PASTE_READBACK_MISMATCH": "paste --fallback type <text>",
        "PASTE_CLIPBOARD_BUSY": "retry once, then paste --fallback type <text>",
        "WAIT_TIMEOUT": "read detail.observed; smaller region or longer --timeout",
        "EXPECT_FAILED": "read error and failShot, fix the cause, rerun from failedAt",
        "PRECOND_FAILED": "read error and failShot, fix the cause, rerun from failedAt",
        "CHECKPOINT_FAILED": "read error and failShot, fix the cause, rerun from failedAt",
        "SETTLE_TIMEOUT": "longer settle, or a smaller region to settle on",
        "STEP_FAILED": "read error; rerun from failedAt",
        "BAD_ARGUMENT": "capabilities --command <name> (usage), or desktop-agent help",
        "ANCHOR_NOT_FOUND": "windows; use the process name of the target; restore it if minimized",
        // macOS-only codes
        "NOT_SUPPORTED_ON_MACOS": "see desktop-agent-macos/README.md (\"Not implemented on macOS\"); use the Windows agent for this",
        "PERMISSION_DENIED": "status (permissions); grant Accessibility / Screen Recording to desktop-agent in System Settings > Privacy & Security, then restart it",
    ]
}
