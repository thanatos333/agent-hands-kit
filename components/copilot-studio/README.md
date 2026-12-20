# copilot-studio — PC Bridge for Microsoft Copilot Studio

Lets a **Microsoft Copilot Studio agent** (or any MCP client that can send an `Authorization: Bearer <key>` header)
operate a Windows PC through the Agent Hands Kit. Copilot Studio runs in the cloud and speaks MCP over
**Streamable HTTP**; the kit's desktop tools are local **stdio** programs. The PC Bridge gateway joins the two.

```
Copilot Studio ──HTTPS + "Authorization: Bearer <key>"──> Tailscale Funnel ──> gateway.py (127.0.0.1:8765/mcp)
                                                                                 ├─ desktop-mcp (stdio)   numbered items
                                                                                 ├─ precision tools       coordinates, OCR, holds …
                                                                                 ├─ PC tools              PowerShell, files
                                                                                 └─ extraServers (opt.)   other stdio MCP servers
                                                                           all input ──> desktop-agent serve (AronaDesktopAgent)
```

Status: 1.1.0 (2026-12-09) adds the **user stop switch** (below). 1.0.0 was built and put into daily use on the
author's PC on 2026-12-08; with the stop switch that PC exposes 38 tools (this build's 30 plus one extra server).

## Folder

| Path | What it is |
|---|---|
| `gateway/gateway.py` | The MCP gateway (FastMCP 4.2.7 + uvicorn). Bearer gate, `/health`, desktop-mcp proxy, PC tools, extra servers |
| `gateway/precision_tools.py` | 15 precision input / recognition tools (wrap the `desktop-agent` CLI) |
| `gateway/check_gateway.py` | Verifies a gateway the way Copilot Studio sees it: health, 401 without / with a wrong / with a bare key, tool list (`--names`, `--descriptions`, `--call`) |
| `gateway/start-gateway.ps1` | Start (or `-Restart`) hidden, log to `logs/gateway.log`, wait for `/health` |
| `gateway/backup-bridge-state.ps1` | **Back up before you change anything**: code, configs, key, logon task, Tailscale status, current tool list, recovery notes |
| `gateway/swap-gateway.ps1` | Replace the gateway code with automatic rollback |
| `gateway/control-stop.ps1`, `control-run.ps1` | The user stop switch: refuse every tool call (optionally with a message to the agent) / accept again |
| `gateway/*.sample.json` | `pc-bridge.config.json` (gateway) and `desktop-mcp.config.json` (allowed apps) templates |
| `setup/setup.ps1`, `setup.cmd` | Installer for a PC (idempotent; backs up and keeps an existing key / config) |
| `setup/build-package.ps1` | Builds `dist/PCBridge-Setup.zip` (gateway + desktop-mcp + desktop-agent + docs, no secrets) |
| `docs/copilot-studio-registration.ja.md` | Registration, re-registration, backup / recovery guide (Japanese) |
| `docs/agent-instructions.ja.md` | Agent instructions template (Japanese) |

## Tools (standard build: 30)

- **desktop-mcp (9)** — `observe`, `click`, `type_text`, `press_key`, `scroll`, `focus_window`, `open_app`, `wait_for`,
  `screenshot`. The default: the model reads numbered items and acts by number. desktop-mcp is a separate, experimental component (`components/desktop-mcp`); the gateway runs without it, minus these 9 tools.
- **Precision tools (15)** — general-purpose input and recognition for screens where numbered items do not appear or
  cannot be trusted: canvas / drawing apps, CAD and 3D viewports, video and image editors, remote desktop windows,
  games, custom-drawn UIs.
  `click_at`, `click_text`, `mouse_move_relative`, `mouse_drag`, `mouse_button`, `key_hold`, `key_down_up`,
  `input_sequence`, `capture`, `find_on_screen`, `cursor_state`, `window_info`, `desktop_lease`, `release_all`,
  `emergency_stop`. Coordinates come from `capture` (`space='shot'`) or `find_on_screen` (`space='screen'`), never
  from guessing.
- **Control (1)** — `control_status`: the user's run / stop state. Always callable, also while stopped.
- **PC tools (5)** — `run_powershell`, `read_file`, `write_file`, `list_dir`, `pc_status`.
- **extraServers** — any stdio MCP server, proxied with a name prefix (`"namespace": "sc"` → `sc_*` tools).

## Install on a PC

Build the package on a PC that has the kit built, copy the ZIP, run `setup.cmd` there:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File components\copilot-studio\setup\build-package.ps1
# last line: PACKAGE_OK <...>\dist\PCBridge-Setup.zip <bytes>
```

Or from a clone: build `components/desktop-agent` (SETUP.md Step 1) and `components/desktop-mcp`, copy `gateway/` to
`%USERPROFILE%\tools\copilot-bridge`, create `api-key.txt` (≥ 16 characters, random) and the two config files from the
samples, `pip install -r requirements.txt`, then `start-gateway.ps1` and `python check_gateway.py --names`.

Then register it in Copilot Studio: **`docs/copilot-studio-registration.ja.md`**.

## Configuration (`pc-bridge.config.json`, beside `gateway.py`)

| Key | Default | Meaning |
|---|---|---|
| `port` / `host` | `8765` / `127.0.0.1` | Listen address (env `PCB_PORT` or legacy `GW_PORT` override the port) |
| `apiKeyFile` | `api-key.txt` | Key file (env `PCB_API_KEY` overrides). No key → the gateway refuses to start |
| `serverName` | `PC Bridge` | MCP server name |
| `owner` | `copilot-bridge` | desktop-agent owner (lease) |
| `desktopTools`, `desktopMcpExe`, `desktopMcpConfig` | on, `desktop-mcp/desktop-mcp.exe`, `desktop-mcp.config.json` | desktop-mcp proxy. `allowProcesses` in that config also gates the precision tools |
| `precisionTools`, `desktopAgentExe` | on, `%USERPROFILE%/tools/desktop-agent/desktop-agent.exe` | Precision tools |
| `guardWords` | `{}` | `{ "<process>" or "*": ["words"] }` — clicks are refused while the window shows one of them (OCR) |
| `pcTools` | on | PowerShell / file tools |
| `controlFile` | `control.json` | The stop switch file (env `PCB_CONTROL` overrides). Missing = run |
| `extraServers` | `[]` | `[{ "namespace": "sc", "command": "C:\\…\\x.exe", "args": [], "instructions": "…", "optional": true }]` |

Relative paths are relative to `gateway.py`; `%VAR%` is expanded.

## Stopping the agent mid-task (1.1.0)

A cloud agent keeps working between your messages. To halt it without closing the chat or killing the gateway:

```powershell
cd $env:USERPROFILE\tools\copilot-bridge
.\control-stop.ps1 -Message "Stop editing; I am using the PC now."   # CONTROL_STOP_OK
.\control-run.ps1                                                    # CONTROL_RUN_OK
```

While `control.json` says `stop`, **every** tool call (desktop-mcp, precision, PC tools, extra servers) except
`control_status` is refused before anything runs. The refusal tells the agent to stop and report, and carries
your message. The file is read on every call: no restart and no re-registration in Copilot Studio. In a local
test the refusal came back in 8 ms. It is a gate for well-behaved agents and a clean audit point; it is not a
sandbox - an agent's own reasoning still decides what it says next, and Ctrl+Alt+F12 (`emergency_stop`) still
blocks the precision input tools on its own.

## What we learned (2026-12-08)

1. **Copilot Studio may keep the tool list from registration time.** After tools were added on the server, the
   server returned 37 tools and Copilot Studio was reaching it (`POST /mcp 200` from Power Platform), yet the agent at
   run time could use only the 14 tools it was registered with. Re-creating the connection and re-publishing did not
   help; **deleting the connector and registering it again** did.
2. **Deleting the connector fails with "referenced by 1 other components"** until the tool is removed from the agent
   **and the agent is published**. Removing alone is not enough.
3. Deleting the connector also deletes its **connection**, so **back up first** (`backup-bridge-state.ps1`).
4. Copilot Studio's API-key auth sends the value as typed: enter `Bearer <key>` yourself. The gateway compares the
   whole header exactly (constant-time); a bare key, double space or trailing newline is a 401.

## Safety

127.0.0.1 only; every request except `GET /health` needs the exact Bearer header; no key → no start. Input only into
`allowProcesses`; desktop-mcp refuses irreversible labels (send / delete / purchase …); optional `guardWords` for the
precision tools; `control-stop.ps1` refuses every tool call (above); **Ctrl+Alt+F12** on the PC stops all input (`emergency_stop` resumes only when the user agrees);
holds ≤ 15 s, sequences ≤ 30 s, everything released in `finally`. `run_powershell` and `write_file` are powerful —
keep the agent instructions' rule: send / post / publish / delete / purchase / pay / credentials only when the user
asked in this conversation.

## Bridge v2 (2026-12-21)

Production now runs the second-generation gateways in **`bridge-v2/`** (pure
Python standard library; the v1 folders above are kept for rollback):

- **Namespaced names** — `win_*` on the PC Bridge, `mac_*` on the Mac Bridge,
  `sc_*` for SolidCraft. No cross-bridge collisions in one agent.
- **Reference-based actions** — `win_observe` returns opaque target refs;
  bare item numbers are refused. `win_click` / `win_type` take `after`
  (`verify` / `delta` / `none`) so a result is confirmed without a separate
  observation call.
- **Newly exposed** — `win_links`, `win_verify`, `win_ref_put` /
  `win_open_ref`, `win_commit` / `win_result`.
- **PC Bridge exposes 45 tools** (18 core + 4 management + 15 precision +
  8 SolidCraft). The Mac Bridge v2 (17 `mac_*` tools) is staged on the Mac;
  its LaunchAgent restart is pending a shell path there, so the Mac still
  serves the v1 names until then.
- Switching is collated and reversible: see `bridge-v2/README.md`
  (`bridge_switch.py`, `bridge_check.py`). The Funnel target never changes.
