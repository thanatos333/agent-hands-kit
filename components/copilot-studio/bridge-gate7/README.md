# PC Bridge hardening (gate 7)

On 2026-12-17 the live PC Bridge (`C:\Users\Atsuya\tools\copilot-bridge\gateway.py`) answered `/health`
while every tool call hung and clients got 504s. A bridge restart fixed it. This folder holds the fix
candidate and a watchdog. **Nothing here is active until `install-gate7.ps1 -Apply` is run.**

| File | Role |
|---|---|
| `gateway.py` | Candidate replacement for the live gateway: the live file plus the changes below (diff is ~50 lines) |
| `bridge_hardening.py` | `CallTimeout` middleware, `run_ps_blocking` / `run_ps` (PowerShell runner that cannot hang) |
| `bridge_watchdog.py` | One check per run: real MCP tool calls, consecutive-failure counter, restart via `bridge_restart.ps1` |
| `install-gate7.ps1` | Backup, compile check in a staging folder, swap (all three files restored on a copy error), register task `AronaBridgeWatchdog`, optional restart. With `-Restart` it fails (exit 3) when `bridge_restart.ps1` exits non-zero, the probe fails or `/stats` (gate 7 only) does not answer. Exit 2 = compile error (live files untouched), 4 = swap failed and restored. Dry run unless `-Apply` |
| `rollback-gate7.ps1` | Remove the task, restore `gateway.py`, `bridge_hardening.py` and `bridge_watchdog.py` from the newest `backup-gate7-*` (a helper absent from the backup is removed), optional restart (non-zero exit = failure). Dry run unless `-Apply` |
| `tests/test_gate7.py` | 20 unit and integration tests on throw-away servers (ports 8784-8786) |
| `tests/stuck_server.py` | Stand-in bridge whose tools can be switched to hang while `/health` stays 200 |
| `tests/smoke_gateway.py` | Starts the candidate `gateway.py` on port 8787 against the live folder (read-only) and calls it |

## Gateway changes
- Every tool call has a time budget (`CallTimeout`). When it runs out, the caller gets
  `[gateway timeout] ...` as a tool error at once and the stuck work is abandoned in the background.
  The wait uses `asyncio.wait`, not `asyncio.wait_for`, because cancelling a call that is stuck in a worker
  thread or a hung stdio proxy never completes.
  - Default budget: 120 s (`GW_CALL_TIMEOUT`).
  - `sc_*` tools: 600 s (`GW_LONG_CALL_TIMEOUT`).
  - Tools with their own `timeout_seconds` / `timeout_ms` / `ms`: that value plus 15 s (`GW_TIMEOUT_GRACE`).
  - Hard cap: 660 s (`GW_MAX_CALL_TIMEOUT`).
- `run_powershell` / `pc_status` are async. PowerShell runs in an abandonable worker thread with
  `stdin=DEVNULL` and `CREATE_NO_WINDOW`. On timeout the whole tree is killed (`taskkill /T /F`) and the final
  read is bounded to 5 s. The old `subprocess.run(timeout=...)` killed only `powershell.exe` and then waited
  without a limit for the pipe. Any grandchild that inherited it (for example `Start-Process`, `ping`, a GUI
  app) blocked the call for its whole lifetime. The tests reproduce this.
- The anyio worker-thread limit is raised from 40 to 100 (`GW_THREAD_TOKENS`).
- `GET /stats` (behind the Bearer key) reports call, timeout and last-timeout counters.
- `/health` is unchanged.
- `GW_BASE` (tests only) lets the candidate run from this folder against the live folder's files.

## Watchdog
Each run makes these real calls over `http://127.0.0.1:8765/mcp` with the Bearer key:
1. `control_status`
2. `pc_status` (PowerShell through a worker thread)

A run fails if either call errors or does not answer within 45 s. A daemon thread with a join deadline covers a
client that hangs during cancellation. If the user stop flag refuses `pc_status`, the run counts as OK.

Restart rules:
- 2 consecutive failed runs (about 10 min with the 5-min task) start `bridge_restart.ps1`.
- Cooldown: 900 s between restarts.
- Cap: 6 restarts per day.
- A `watchdog.pause` file next to the state file skips checks.

Logs go to `watchdog.log` and state to `watchdog-state.json` in the bridge folder.
