# Verified navigation and compact views for Windows

This opt-in mode runs in the Python stdio MCP wrapper against Windows desktop-agent
1.16.0 (kit v0.23.0). The folder name is historical. Keep the agent running.
No changes to native reflexes, raw request, the CLI or PC Bridge. Use a separate
wrapper process per user and desktop.

## Start and compare

From the repository root with Python 3.10+ on Windows, use the same Python
interpreter for the optional dependency and your MCP host.

```powershell
python -m pip install "Pillow>=10"
$env:AHK_ADAPTIVE = "1"
python desktop-agent-macos/mcp/ahk_mcp.py
```

The last command waits for MCP messages on stdin. For regular use set the
environment on the host's MCP server entry and restart that entry. For example,
replace the example path with the checkout path.

```json
{"mcpServers":{"ahk":{"command":"python","args":["C:/src/agent-hands-kit/desktop-agent-macos/mcp/ahk_mcp.py"],"env":{"AHK_ADAPTIVE":"1"}}}}
```

For a reference run use `AHK_ADAPTIVE=observe`. It still checks and records
the same skills and computes predictions but always requests and forwards
the uncropped image at the requested scale. It is a control for image policy,
not a timing baseline for the unmodified kit. Compare runs of the same task
with the same window, scale and checks. To revert, unset the variable and
restart the wrapper. The default wrapper needs no Pillow.

## Ask the agent to use the adaptive tool

Use `adaptive` for repeatable navigation only. Look up the current foreground
hwnd via `windows`. Pick checks that distinguish real states, such as a pixel
on a selected tab or a unique UIA label appearing. For example, on a test
window where the labels actually change, submit the following two tool arguments
in separate consecutive calls, substituting your hwnd and checks.

```json
{"op":"run","hwnd":12345,"steps":[{"do":"key","chord":"ctrl+f","precond":{"uiaText":"Document body"},"expect":{"uiaText":"Find panel"}}]}
```

```json
{"op":"run","hwnd":12345,"steps":[{"do":"key","chord":"esc","precond":{"uiaText":"Find panel"},"expect":{"uiaText":"Document body"}}]}
```

The second example requires the body label to have disappeared while the panel
was open. Each step checks that the expected state is absent before acting.
The server checks the process and hwnd, then waits for each positive result.
Allowed checks are `window` (title substring), `uiaText` or `pixel` (physical
x, y, #RRGGBB, optional tolerance 0–64). All supplied keys must match.
Allowed keys are tab, shift+tab, left, right, up, down, home, end, ctrl+tab,
ctrl+shift+tab, ctrl+f, ctrl+l and esc. A click or scroll requires x and y
inside the target and a precondition pixel at those exact coordinates. A scroll
also needs a signed delta. A pixel match cannot establish button semantics.
Never use for sending, buying, submitting, saving or destructive workflows.
Use the native transaction protocol for consequential work. Foreground checks
cannot eliminate races with other desktop activity.

A verified run returns a skill ID. Consecutive runs within 30 seconds, with
matching window identity and last expect equal to next precond, also return
a chain ID (up to eight actions). No input is triggered by learning.
Use `{"op":"inspect","skill":"ID"}` to review the steps. From the same start
state call `{"op":"replay","hwnd":12345,"skill":"ID"}` with the skill or chain
ID. The original window, PID, class, process, geometry and starting title must
match. Every step is checked again. When two successful transitions agree on
the ending foreground title, a subsequent prediction hit saves the extra image
read. Different titles force a fresh picture. Failed checks stop execution and
reset confidence. If a picture is unavailable after verification, inspect state
before continuing. Never automatically resubmit a partial or uncertain run.
`failedAt` indexes the compiled sequence (checkpoint, action pairs, zero-based).

Use `{"op":"list"}` or `{"op":"forget"}`. Up to 64 skill definitions live
only in wrapper memory. Restarting the wrapper clears them. A changed server
instance invalidates them at the next run or replay. Unchecked actions are
never learned. The agent's normal logging and failure screenshots still apply.

## Image coordinates and measurements

Named screenshot and step-based tools compare the decoded JPEG with the previous
source at the same geometry and foreground. Identical images produce text only.
A changed region gets a 16 px margin. Large views are resized to at most 320,000
pixels. At 24 consecutive crops the next view refreshes the whole context.
Map each axis using `screen = origin + displayed * pixelScale`. For fine work
request `screenshot` with `full:true, scale:1`. A full request in the same
viewport increases the next three changed views to a 64 px margin and up to
640,000 pixels. Differences below capture resolution or lost to JPEG may be
invisible. Never use unchanged pixels as proof of a successful operation.

Read the local report without starting the agent or sending any input.

```powershell
python desktop-agent-macos/mcp/ahk_adaptive.py
```

The default log is `%USERPROFILE%\.agent-hands-kit\adaptive.jsonl` (override
with `AHK_METRICS`). One append per measured run, replay or named visual call.
Metrics exclude screenshots, titles, typed text and application names. The
new log is local and append-only. Archive or delete it when finished.
The report groups by mode, operation and step count. Compare successes/calls,
p50ms and p95ms (wrapper wall time excluding log writes and model time),
http (local agent calls), hits/misses, skippedShots, missingViews and textBytes.
The raw rows also include session, opaque skill ID and server sequence time
when available. recordedCallDelta sums original separate calls minus one for
successful replays. It is a comparison to the recorded procedure, not a count
of model calls. Pixel reduction compares only received images to delivered
images. A skipped capture counts separately. Use the model host's actual usage
records for billed tokens. Local decoding and resizing can add CPU time.
`python desktop-agent-macos/mcp/test_adaptive.py` runs the small mock test.
