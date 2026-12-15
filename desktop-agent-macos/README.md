# desktop-agent for macOS

A native Swift build of the Agent Hands Kit **desktop-agent**, speaking the same HTTP protocol as the
Windows desktop-agent **1.7.2**: `POST http://127.0.0.1:8791/` with an `X-Token` header and a JSON body
`{"action": ..., ...}`; replies `{"ok":true,"data":{...}}` or `{"ok":false,"error":"...","code":...,"hint":...,"next":...,"see":...}`.

- No dependencies: Foundation, AppKit, CoreGraphics, ApplicationServices (Accessibility), ImageIO, ScreenCaptureKit.
- macOS 13 or later (Apple silicon and Intel; the CI build is universal).
- Status: **0.1.0, built and protocol-tested in CI; not yet verified on a real Mac** (see "Verified / not verified").

## Install (prebuilt, from GitHub Actions or a release)

1. Download `desktop-agent-macos.zip` (Actions run → Artifacts, or a `desktop-agent-macos-v*` release) and unzip it.
   Inside: `DesktopAgent-app.zip`, `scripts/`, this README. Unzip `DesktopAgent-app.zip` too.
2. The app is **not notarized** (no paid Apple Developer Program). Remove the quarantine flag the browser added,
   or Gatekeeper refuses to start it:
   ```sh
   xattr -dr com.apple.quarantine DesktopAgent.app scripts
   ```
3. Re-sign it with your stable local identity (strongly recommended, see "Signing and permissions"):
   ```sh
   scripts/create-signing-identity.sh          # once per Mac
   scripts/sign.sh DesktopAgent.app
   ```
4. Install and start at login (LaunchAgent, user only):
   ```sh
   scripts/install.sh DesktopAgent.app         # -> ~/tools/desktop-agent/DesktopAgent.app
   ```
5. Grant **Accessibility** and **Screen Recording** to *DesktopAgent* in System Settings → Privacy & Security
   (or run `~/tools/desktop-agent/DesktopAgent.app/Contents/MacOS/desktop-agent permissions --prompt`), then restart:
   `launchctl kickstart -k gui/$(id -u)/com.thanatos333.ahk.desktop-agent`.
6. Check: `~/tools/desktop-agent/DesktopAgent.app/Contents/MacOS/desktop-agent status` → `"platform":"macos"`,
   `"permissions":{"accessibility":true,"screenRecording":true}`.

## Build on the Mac (Xcode Command Line Tools only)

```sh
xcode-select --install          # once; full Xcode is not needed
cd desktop-agent-macos
scripts/build-local.sh          # swift test, release build, DesktopAgent.app, signed with the local identity
scripts/install.sh dist/DesktopAgent.app
```
CI (`.github/workflows/desktop-agent-macos.yml`) does the same on GitHub's free macOS runner (plus the protocol
tests on Linux) and uploads the zip as an artifact; a tag `desktop-agent-macos-vX.Y.Z` also attaches it to a draft release.

## Signing and permissions (TCC)

macOS has no "administrator" level for input; instead the binary needs two privacy grants:
**Accessibility** (synthetic input, focusing windows, the UI tree) and **Screen Recording** (screenshots,
window titles of other apps). `status` reports them in `permissions`, and `elevated` is always `false`.

The grants are bound to the code signature's *designated requirement*:

| Signature | Designated requirement | After a rebuild |
|---|---|---|
| ad-hoc (`codesign -s -`, what CI and a plain `swift build` produce) | the exact cdhash of this build | **grants are lost** (macOS treats it as a new app; remove the old entry and add the new one) |
| self-signed identity (`create-signing-identity.sh` + `sign.sh`) | `identifier "com.thanatos333.ahk.desktop-agent" and certificate leaf = H"…"` | **grants are kept** as long as the same certificate signs it |

So: create the identity once per Mac and sign every build with `scripts/sign.sh`. The certificate lives in your
login keychain; keep it (exporting it to a `.p12` lets another Mac or a reinstall reuse it).

Who gets the permission: when the server runs as the LaunchAgent (recommended), the grant belongs to
DesktopAgent.app. If you start `desktop-agent serve` by hand from Terminal, macOS attributes it to **Terminal**
(or iTerm…), so that app would need the permissions instead.

Without Accessibility, input actions fail with code `PERMISSION_DENIED` (macOS would silently drop the events);
without Screen Recording, captures fail with `PERMISSION_DENIED` (macOS would return only the wallpaper).

## Protocol compatibility

Same transport, token file, STOP file, logs and envelope as Windows 1.7.2:

- `127.0.0.1` only; port `DESKTOP_AGENT_PORT` (default 8791); base dir `DESKTOP_AGENT_DIR` (default `~/tools/desktop-agent`):
  `token.txt` (48 hex chars, created on first start, mode 600), `STOP` (refuses everything except ping/status/idle),
  `logs/agent-YYYYMMDD.log` (one JSON line per action), `shots/`.
- 401 `{"ok":false,"error":"unauthorized: missing or bad token"}` without the right `X-Token`.
- Errors: `"error":"<Type>: <message>"` (`InvalidOperationException` for argument errors, `AgentError` for coded ones),
  coded errors carry `code`, `hint`, `detail`, `next`, `see` exactly like Windows.
- Desktop actions add `elapsedMs` and `fg` (`process`, `title`, `hwnd` of the front window) to `data`.
- **Auto lease**: every input action holds a 20 s lease for its `owner` (default `"default"`); input from another
  owner meanwhile fails with `DESKTOP_LEASED`; `lease-acquire` (ttl 5–3600 s, default 300) preempts an auto lease but
  not another owner's explicit lease. Same rules as Windows, including `hwnd` binding (`WINDOW_NOT_FOREGROUND`).
- `step` / `sequence`: steps run in order; a step's `delay` is waited **before** that step (to hold a key put the
  delay on the following keyup); no `wait` step; `sequence`/`step`/`status`/`ping`/`stop-server` are refused inside;
  `precond`, `expect`, `settle`, `checkpoint`, `guardHwnd`, `dryRun`, `quiet`, `receipt`, `verbose` as on Windows.
  A failed step makes `step` return `ok:true` with `data.error/code/failedAt` and still the screenshot.
- `step` shot defaults: JPEG q80, scale 0.5, inline; settle = wait until still (200 ms, max 1000 ms).
- `screenshot`: `rect` / `client` / `window` / full; `format` png (default) / jpg / jpeg; `quality`; `scale` (0,1];
  `inline` → `data.image` (Base64), `mime`, `imageBytes`; over 8 MiB inline falls back to a file + `warning`.
- `mouse-stream` (1.7.2): same options, limits and messages; the button is always released.
- `status` adds: `platform:"macos"`, `agentVersion`, `permissions{accessibility,screenRecording}`, `secureInput`,
  `pixelScale`, `osVersion`, `captureBackend`, `executable`. `serverVersion` is the protocol level, `1.7.2`.

Implemented actions: ping, status, idle, stop-server, lease-acquire/-release/-status, release-all, windows, monitors,
focus, close, screenshot, snapshot, look (without OCR), pixel, histogram, wait-stable, wait-for (no `text` condition),
click (x/y, element, anchorWindow+relX/relY, ix/iy image coordinates; button, count), drag, scroll, move (absolute,
relative, relative with steps/intervalMs), mouse-stream, path (without pen pressure), key, keydown, keyup, hold, type,
paste, clipboard-get, clipboard-set, setvalue, scrollintoview, launch, sequence, step.

### Not implemented on macOS (`NOT_SUPPORTED_ON_MACOS`)

raw (Windows SendInput records), pen-down/move/up/stroke and pen pressure, plan, watch, watch-status, events and all
`detector-*` (v1.6/1.7 reflexes), find-image, find-text and OCR (`look --ocr`, `wait-for` `text`), `screenshot --changed`.

### macOS mappings (behaviour that differs by nature)

- **Coordinates are screenshot pixels**, as on Windows: API pixel = global display point × `pixelScale`
  (the main display's backing scale, 2 on Retina). A full-screen `scale:1` screenshot of a 1440×900-point Retina
  screen is 2880×1800 and `click {x:2880/2...}` hits its centre. The server converts to points for CGEvent/AX.
  Displays with a different scale from the main one are mapped with the main display's scale (not verified).
- `hwnd` is the CGWindowID; `className` is the app's bundle id; `client` is the window minus a 28-point title bar
  (approximation); `cloaked` = not on screen and not minimized (another Space, hidden app).
- Keys: Windows names work (`ctrl`, `alt`=Option, `shift`, `win`/`meta`=Command, `enter`, `f1`…`f20`, letters, digits),
  plus `cmd`/`command`, `opt`/`option`, `fn`, and raw `mac:0x24`. `vk:` (Windows virtual keys) and `scan:` (set-1 scan
  codes, e.g. games' WASD) are translated. **`ctrl` means Control, not Command**: send `cmd+c` for copy on a Mac.
  `printscreen`, `numlock`, `pause`, `scrolllock`, `f21`–`f24` do not exist on a Mac keyboard (error).
- `paste` sets NSPasteboard, reads it back (strict/lenient, same result kinds and error codes) and presses **Cmd+V**.
  macOS has no clipboard lock, so `settle.free` is always true.
- `scroll` `delta` keeps Windows wheel units (120 = one notch, negative = down) and is sent as line scrolls.
- `move` with `relative` and `mouse-stream` move the cursor by the delta and also put the raw delta into the event's
  delta fields (what games reading mouse deltas see); `noCoalesce` is accepted and has no effect.
- `snapshot` walks the Accessibility tree with the UIA limits (depth 10, 1500 raw elements, max 300 kept), maps AX
  roles to UIA type names (AXButton→Button, AXTextField→Edit, …) and actions to patterns (AXPress→invoke, settable
  value→value, …). Element ids stay stable per path like on Windows.
- `launch {"app": ...}` accepts an app name (`TextEdit`), a bundle id, a `.app` path, an executable path or a URL;
  `args` is split like a shell line. The MCP wrapper's own `launch` tool runs on the client, not here.

## Known limits (macOS)

- Nothing works on the **login window, the lock screen or while the screen saver is up**: `locked` is true and input
  and capture actions are refused (same rule as the Windows secure desktop). Unlock first.
- **Secure input** (password fields, some terminals with "Secure Keyboard Entry") blocks synthetic typing system-wide;
  `status.secureInput` shows it.
- Without Screen Recording, other apps' window titles are empty and captures are refused.
- Fullscreen apps on their own Space, Mission Control and system UI may not be reachable by focus/AX.
- Apps that read raw HID input (some games, anti-cheat) may ignore CGEvent input.
- The Mac must stay awake and logged in to the GUI session (the LaunchAgent only runs in an Aqua session).

## Using it from a client

The protocol is identical, so a client only needs the URL and the token: on the Mac `~/tools/desktop-agent/token.txt`.
The server listens on 127.0.0.1 only (same as Windows); from another machine use an SSH tunnel, for example
`ssh -N -L 8791:127.0.0.1:8791 user@macbook`, and give the client the Mac's token.

```sh
TOKEN=$(cat ~/tools/desktop-agent/token.txt)
curl -s -H "X-Token: $TOKEN" -d '{"action":"status"}' http://127.0.0.1:8791/
curl -s -H "X-Token: $TOKEN" -d '{"action":"step","steps":[{"do":"key","chord":"cmd+space"}],"inline":true}' http://127.0.0.1:8791/
```
The binary is also a small client: `desktop-agent status`, `desktop-agent request '{"action":"windows"}'`,
`--owner NAME` adds the lease owner.

### MCP wrapper (Claude Desktop etc.)

`mcp/ahk_mcp.py` is the Agent Hands Kit MCP wrapper (stdio, Python 3 standard library only) with macOS support.
On Windows with no settings it behaves as the original wrapper (same requests, same tool list); on other systems
it reads `~/tools/desktop-agent/token.txt`, launches apps through the agent's `launch` action and reports the
screen size the agent returns. Optional environment variables: `AHK_API_URL`, `AHK_TOKEN_PATH`
(or `DESKTOP_AGENT_PORT` / `DESKTOP_AGENT_DIR`), `AHK_LAUNCH` (`local` | `server`), `AHK_SCREEN_SIZE`.
It also fixes two requests the server never accepted: `right_click` now sends `{"do":"click","button":"right"}`
and `drag` sends `x1/y1/x2/y2`.

Claude Desktop on the Mac (`~/Library/Application Support/Claude/claude_desktop_config.json`):

```json
{ "mcpServers": { "agent-hands-kit": { "command": "/usr/bin/python3", "args": ["/Users/YOU/tools/ahk-mcp/ahk_mcp.py"] } } }
```

`ctrl` in key chords is the Control key on macOS (not remapped); use `cmd+c`, `cmd+v`, `cmd+tab` for Command shortcuts.
`python3 mcp/test_ahk_mcp.py` checks the wrapper offline; CI also runs `mcp/mcp_smoke.py` against the built app.
## Verified / not verified

- Verified in CI: the protocol layer (JSON parsing, envelope, token/401, STOP, lease, every action's argument handling,
  step/sequence semantics, paste readback logic, screenshot options, snapshot ID/diff logic, HTTP loopback) on Linux
  and macOS, and the universal release build.
- **Not verified yet (needs a real Mac):** actual input delivery, focus switching under macOS 14+ activation rules,
  ScreenCaptureKit capture and colours, multi-display and mixed-scale layouts, AX tree quality per app, TCC prompts and
  grant persistence with the self-signed identity, the LaunchAgent, games reading deltas.
