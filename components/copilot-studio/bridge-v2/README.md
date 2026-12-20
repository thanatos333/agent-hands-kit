# bridge-v2 — PC Bridge / Mac Bridge, second generation

Production gateways since 2026-12-21 (PC Bridge switched over on that date;
Mac Bridge staged, switchover pending a shell path on the Mac — see
"Mac Bridge" below). Pure Python standard library: no FastMCP, no uvicorn.

## What changed vs the v1 gateway (`../gateway/`, `../bridge-gate7/`)

- **Namespaced tool names.** Every Windows tool is `win_*`, every Mac tool is
  `mac_*`; extra stdio servers keep their namespace (`sc_*` for SolidCraft).
  With both bridges registered in one Copilot Studio agent, no name can
  collide, and the agent cannot silently act on the wrong machine.
- **Act by reference, not by number.** `win_observe` annotates every item with
  an opaque target ref (`win:o<rev>:i<n>`) that stays valid when the item
  numbering shifts. `win_click` / `win_type` refuse bare numbers before
  anything is sent downstream.
- **Three-tier operation results.** Action tools accept `after`:
  `verify` (run the saved verify conditions, return the three-valued verdict),
  `delta` (return only the snapshot delta), or `none`. A passing result
  returns neither a full observation nor an image, which removes the separate
  confirmation call that used to follow ~13% of operations.
- **The kit's newer tools are exposed**: `win_links` (hyperlinks with refs),
  `win_verify`, `win_ref_put` / `win_open_ref` (park long values server-side,
  pass short refs), `win_commit` / `win_result` (verified one-shot
  transactions; an unknown outcome is re-queried, never re-sent).
- **Connection preservation (P0).** Tests and production are separate file
  sets; a switch is a three-way collation (`bridge_switch.py`: recorded route
  vs manifest vs live check) and swaps only the gateway process behind the
  unchanged Funnel target. `bridge_check.py` verifies a bridge exactly the
  way a client sees it (health, auth refusals, exact tool list, control gate,
  downstream probe) against a manifest.

## Files

| Path | What it is |
|---|---|
| `gateway_v2.py` | PC Bridge v2 server (stateless JSON-RPC POST /mcp, Bearer auth except /health) |
| `bridge2_core.py` | Core tool layer: observe refs, after-tiers, links/verify/ref/transaction exposure |
| `prod_frames.py`, `game_tools2.py`, `ps_runner.py` | Management tools (PowerShell/files), precision tools, per-call budget |
| `sc_proxy.py` | Lazy stdio proxy for extra servers (SolidCraft), re-applying the `sc_` namespace |
| `frame_schemas.py` | Tool schemas for the frame tools |
| `bridge_check.py` | Manifest-based bridge verification (local and via Funnel) |
| `bridge_switch.py` | Three-way collation + switch planning/audit |
| `bridge_watchdog2.py` | Watchdog for the v2 tool names |
| `start-gateway-v2.ps1`, `bridge_restart_v2.ps1` | Start / restart the production gateway task |
| `desktop-mcp.config.sample.json` | desktop-mcp config template. Production sets `observeAfterAction: false` — the bridge, not desktop-mcp, attaches post-action results |
| `mac/gateway_v2.py` | Mac Bridge v2 (17 `mac_*` tools, bridge-side snapshot delta) |
| `tests/` | `candidate_fixture.py` (end-to-end Notepad fixture), `gate_probe.py`, `keepalive_probe.py`, `prod_verify.py` |

## Operational notes

- The request body is drained **before** any early return (auth, routing).
  A keep-alive proxy (Tailscale Funnel) reuses backend connections; an unread
  body corrupts the next request's framing and surfaces as a spurious 400.
  `tests/keepalive_probe.py` is the regression test; it was written after the
  first production switchover attempt rolled back on exactly this.
- The control gate is judged on internal tool ids, never on external names,
  so renaming tools cannot break the user's stop switch.
- The watchdog probes the v2 names (`win_control_status`, `win_status`) and
  must be paused (`watchdog.pause`) while the gateway process is swapped.

## Mac Bridge

`mac/gateway_v2.py` is deployed to the Mac as a staged file next to the v1
`gateway.py`. Switching requires restarting the LaunchAgent
(`com.thanatos333.ahk.mac-bridge`), which needs a shell on the Mac; the v2
code is verified off-device against a stub wrapper (17 tools, gate, delta,
unknown-name refusal). Until the restart, the Mac keeps serving the v1 names
and the Studio instructions describe both generations.
