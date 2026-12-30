# Verified navigation and compact views for Windows

This opt-in mode runs in the Python stdio MCP wrapper against Windows desktop-agent
1.16.0 (kit v0.24.0). The folder name is historical. Keep the agent running.
Use the matching Windows build from main for the speed profile. Use a separate
wrapper process per user and desktop.

## Start and compare

From the repository root with Python 3.10+ on Windows, use the same Python
interpreter for the optional dependencies and your MCP host.

```powershell
python -m pip install "Pillow>=10" "numpy>=1.24"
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
in wrapper memory. Restarting clears session IDs. Repeated successes can also create persistent templates as described below. A changed server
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

## Local vision, GPU tracking and parallel recognition

Windows の標準インストール済み環境では、作業中の AHK ジョブを終了し、
信頼できるリポジトリのルートで以下を実行します。PC の Codex にこの作業を
依頼する場合も同じです。カスタム環境は下の手動設定を使ってください。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Install-Vision.ps1 -Codex -Compact
```

Python 3.10 以降の 64 ビット版、.NET 10、Visual Studio C++ x64、
Windows SDK の fxc が必要です。Codex CLI を使わない場合は -Codex を外し、
表示された Python とスクリプトを MCP ホストに登録します。既存の MCP 設定は
自動削除しません。同じデスクトップを操作するホストは一つに絞ってください。
インストール後はホストを再起動し、次の順で確認します。

1. `vision` に `{"op":"guide"}` を渡し、操作例を取得します。
2. `vision` の `status` で GPU の設定を確認します。設定済みと実動作は別々に確認します。
3. `windows` で前面の hwnd を調べます。必要なら `screenshot` に
   `{"full":true,"scale":1}` を渡します。表示座標から物理座標への変換には
   応答の origin と pixelScale を使います。
4. 位置を見たいだけなら scan、校正済みの色検出器を高速追跡するなら shadow、
   繰り返しの画面操作には adaptive を使います。結果は report で比較します。

### Scan recipe

Example MCP arguments for `vision`. Substitute observed numbers. This is a read-only burst.

```json
{"op":"scan","hwnd":12345,"rect":[100,100,320,180],"targets":[[30,20,12,12],[150,40,16,16]],"frames":12,"hz":30,"workers":2}
```

- The rect is in physical screen pixels. Each target is a tight [x,y,width,height]
  **relative to the rect** and present in frame one. Re-teach on each call.
  The built-in statistical classifier learns a 4096-bin foreground/background
  RGB likelihood table per target. It needs contrasting, visually distinctive
  patches of fairly stable size. The score is a response, not a calibrated probability.
  It will not recognize arbitrary object names. Similar backgrounds, duplicate
  objects, scaling or occlusion can cause loss or a wrong match.
- Each iteration captures once. Up to four patch searches and one optional
  model share the frame. Two workers by default, one when only one job exists.
  `workers:1` forces serial execution. The wrapper waits for this frame's jobs
  before capturing another. It never parallelizes desktop inputs or submits guesses.
- Whole-region detection is capped at 15 Hz. Between detections the patch tracker
  searches near the last position. The target sample rate is 1–30 Hz, 1–60 frames,
  with a 4 s scheduling cutoff. A pending capture/inference can run longer.
  This is the local observation layer. Native watches have an independent tick.
- Only final boxes and counters reach the host. Add origin to each box's x and y.
  A null slot means no confident match. Do not act on a missing box. A failed
  observation should prompt checking window focus or shrinking the rect.
- Optional neural detector: pass `-Model C:\models\yolo11n.onnx` during install or
  set `AHK_VISION_ONNX` on the MCP host and install onnxruntime-directml in its
  venv. Use a trusted local raw YOLO11 detection export (batch 1, FP32 RGB,
  640 square, nms=False). No weights are downloaded by this kit.
  Set `classId` to the zero-based class of that export. Slot zero holds the
  highest scoring detection (minimum 0.5) or an interim patch track.
  `modelSampled` distinguishes them. The provider reports session preference,
  not proof that every operator ran on the GPU. ONNX preprocessing is on CPU.

### Fixed region states

With the v0.24.0 Windows speed profile already installed, close the MCP
wrapper, back up its directory and copy the updated `ahk_*.py` files into
that same directory. Keep the existing interpreter, settings and agent.
Restart the MCP host. This Python-only update needs no native build or
additional packages. Skip Install-Vision.ps1 for this update.

Use this for a fixed icon, indicator or HUD with a few familiar states.
Prefer UI Automation for accessible text. Start with `vision {"op":"profile"}`
to list saved IDs. Get the foreground hwnd and physical screen coordinates
as in the scan recipe. Send these arguments to vision one call at a time,
substituting live values and the returned ticket.

```json
{"op":"read","profile":"lamp","hwnd":12345,"rect":[120,160,28,28],"preview":true}
{"op":"teach","profile":"lamp","ticket":"replace_me","label":"on"}
{"op":"read","profile":"lamp","hwnd":12345,"rect":[120,160,28,28],"frames":15,"hz":15}
{"op":"profile","profile":"lamp"}
```

- Teach only independently verified states, including other states such as
  off. A ticket refers to the last captured frame, expires after 120 seconds
  and is single-use. Keep at most 32 pending. Teach `?` for a negative
  example. Treat `?` as unknown. Verify separately before sending any input.
- A single read normally returns only a state. A burst adds the actual
  frame count and [zero-based index, state] pairs for the first frame and
  transitions. Only preview sends the last crop and, in manual mode, a ticket.
  Limits are 7–512 px per side, 60 frames, 30 Hz, a 4 s acquisition
  window. These are request limits. Capture and inference can take longer.
- Profiles bind to process name, window class, size, relative region and
  label source. Update the physical coordinates after moving a window.
  Use a fresh ID after a layout, scale, theme or meaning change.
- Each example uses 49 luminance cells and three channel means. Feature
  matches can collide. With two or more states, the wrapper precomputes
  a nearest-centre classifier. For two states with at least three distinct
  examples each, it also searches single features and pair differences for
  a separating threshold, checking the latest example per state. A passing
  rule takes priority. Distance and ambiguity checks can reject a guess.
  This is a bounded search with no external training service or PySR runtime.
- Optional automatic learning uses a separate profile. Add `"classId":0`
  (substitute the configured class) on every read to learn detected (score
  ≥0.90) and quiet (≤0.05) from the configured YOLO11 model. Other scores
  yield `?`. Unknowns go to the model. After 15 skips the next frame also
  goes to the model. Observe mode compares every frame. A conflicting exact
  match stays on the model path while retained. Teacher agreement alone
  cannot establish accuracy.
- Use non-sensitive ASCII letters, digits, underscores or hyphens for IDs
  (1–32) and labels (1–16). Up to 32 profiles, 16 states plus unknown and
  12 distinct examples per state. Features preserve rough visual content.
  IDs, labels and features are stored locally in the adaptive SQLite file.
  Set AHK_PERSIST=0 before startup for memory-only learning. Delete one
  active profile with `{"op":"drop","profile":"lamp"}`. Navigation purge
  is separate. Metrics remain in JSONL.
- Match profileKey from profile to `vision {"op":"report"}`. Compare
  symbol.read frames, unknown, exact, formula, linear, modelRuns, avoided,
  audits and disagreements. For symbol.teach compare wrong against judged
  (reviewed non-unknown predictions). Reviews can be biased. Compare
  medianBurstLocalP95us (feature extraction and local classification only)
  with p95ms (whole call), textBytes, imageB64Bytes and sentPx on comparable
  tasks. Avoided counts local model calls. These metrics do not measure
  LLM calls or billed tokens.

### Native watch recipe

Use the detector lifecycle in AGENTS.md first. With no other active watch, call
`vision` with `{"op":"shadow","detector":"my-calibrated-color"}` then
`{"op":"status"}` within 5 seconds. It adds a short-lived shadow watch without
sending input. It does not replace other watches or set the server tick.
This route uses a calibrated detector, never a scan box as authorization.

The GPU counts hits, x/y sums and component roots. Every 4-connected component
has at least one pixel without a north or west neighbour. One root certifies a
single component. Multiple roots, possible overflow or multiple-object mode
retain the original point and CPU path. The host reads 16 bytes on the fast
path and divides sums by area. Look for increasing autoColor.momentHits.
The existing CPU sampler may select the CPU, cross-check frames or turn off
GPU scoring. A configured DLL alone proves nothing about performance.
Check dxgiErrors, momentFallbacks, checks and gpuTimeouts. Use a single
edge-triggered shadow color watch on the primary display with async readback off.

### Manual setup, comparison and rollback

For a custom installation, publish the Windows agent with its matching rebuilt
DLL as in SETUP.md. Enable AHK_WATCH_DXGI_SHADOW, AHK_WATCH_AUTO_TRACK and
AHK_WATCH_GPU_MOMENTS with value 1 in the server environment and restart.
The installer uses a vision.enabled marker in the agent directory for those
defaults plus AHK_WATCH_REGIONS and AHK_WATCH_ADAPTIVE. Explicit environment values override it. Remove that marker
and restart to restore the stock defaults. Use the same Python setup as above,
including numpy. The native watch features are independent of MCP.

Compare the same burst at workers 1 and 2. JSONL frameP95ms covers capture,
decode and inference, excluding pacing. The report's p95ms covers a whole
tool call including pacing. lost counts missing box slots. Snapshot GPU counters
are cumulative within the watch. The log does not contain frame pixels or labels.
To revert a standard upgrade, stop an idle server, restore the previous exe and
DLL from the printed backup, restore the previous marker state, then start
AronaDesktopAgent and run doctor.ps1 -Deep. Remove only the new ahk-vision
MCP registration if it was added.

## Speed profile

Use the source installer above on an idle standard Windows setup. Close the
wrapper first. Repeating the command recognizes a generated ahk-vision Codex
registration and keeps its interpreter and settings. Omit -Model on upgrade.
The backup then includes the replaced wrapper files. For manual installations
copy all five ahk_*.py modules together, rebuild the agent and DLL, and enable
AHK_ADAPTIVE=1. Restart the host and check that vision status contains a
non-null lanes object, even when empty. Older builds share the same 1.16.0
version number, so version alone cannot prove support for these flags.

### First minute

1. Call `vision {"op":"guide"}`. With -Compact or AHK_MCP_COMPACT=1 only
   vision, adaptive, describe and call are advertised. Use `describe {}` to
   list names, `describe {"name":"snapshot"}` for a schema, then
   `call {"name":"snapshot","args":{"query":"Details","limit":3}}`.
   All existing handlers retain their authority. The generic call tool can
   send input, so keep host approval controls. AHK_MCP_COMPACT=0 forces full
   discovery. Hosts with per-tool policies should retain full discovery.
2. Get the foreground hwnd with `call {"name":"windows","args":{}}`.
   Use a narrow snapshot. The on profile batches properties for each UIA
   element while keeping traversal limits and live references. A provider
   exception can fall back to the ordinary traversal.
3. For navigation choose short or route below. For read-only detection start
   with the scan example. Call `vision {"op":"report"}` for local measurements.

### Short form and routing

Use observed values. Each check must distinguish the current state from the
next one. The labels in these examples refer to panel contents that disappear
on switching, not labels in a persistent tab strip.

```json
{"op":"short","hwnd":12345,"code":"Home panel|ctrl+tab|Details panel|ctrl+shift+tab|Home panel"}
```

Checks alternate with actions. Bare labels or u:label use UIA, w:text matches
a title, @x,y,#RRGGBB[,tolerance] checks a pixel. Use a navigation chord,
tab:ExactName for UIA selection, click or scroll:-120. Click and scroll take
the immediately preceding pixel coordinates. For literal pipes, combined
checks or significant outer spaces use run with JSON. All forms compile to
the same guarded sequence, up to eight actions. No scripting or arbitrary keys.

```json
{"op":"route","hwnd":12345,"options":["Home panel|ctrl+tab|Details panel","Home panel|tab:Details|Details panel"]}
```

Supply two to four equivalent, already authorized one-step alternatives as
short strings or run step objects with identical precond and expect. A tab
step uses `{"do":"select","name":"Details"}` with those checks and resolves a
unique visible enabled TabItem through SelectionItemPattern. Verify that
every option reaches the same target. Only one is submitted per request.
Unmeasured candidates are sampled in order on separate requests. Thereafter
the lowest moving mean sequence time plus a failure penalty wins. Never
repeat a failed request without checking the actual state. Routing is limited
to supported navigation, with no external application plug-ins or shell calls.

### Persistent templates

Two consistent verified uses create a template of the steps. Use adaptive
library to list IDs, then library with template to read the slot numbers.
For instance, slot 0 and slot 1 could represent two panel labels.

```json
{"op":"bind","hwnd":54321,"template":"REPLACE_ID","values":["Home panel","Details panel"]}
```

Bind checks process/class fingerprint and window dimensions, translates
coordinates to the current origin and returns a preview and session skill ID.
It sends no input. Inspect the entire preview and current layout, then use
replay only for the intended navigation. A matching process name and window
class do not establish application identity. No cross-session prediction trust
is imported. Forget clears session memory. Purge with template ID removes
that template and resets session skills. Purge with template "all" also clears
route history. Purge does not remove logs or backups.

SQLite lives beside the metrics file (default adaptive.sqlite3). It holds up
to 128 templates and 512 route summaries. Templates store relative pixels,
colors, key chords, scroll amounts, window size, label slot numbers and a
digest of process/class. Route fingerprints include digests of the checks.
Hashes can reveal predictable labels by guessing. Treat the DB as private.
AHK_PERSIST=0 disables new template learning and route selection. Existing
templates can still be inspected, bound or purged.

### Capture and pacing

Local Windows scan requests immutable shared BGRX memory through the existing
authenticated screenshot API. A fresh random mapping is kept for up to
1.5 seconds or four slots. NumPy views the pixels directly. Feature extraction
and ONNX preprocessing still allocate buffers. This is zero-copy for local
pixel transport only. Explicit AHK_API_URL, AHK_SHARED_FRAME=0 or older servers
use PNG. A missing or expired mapping triggers one fresh read-only PNG capture.
A changed foreground aborts the scan. Custom screen layouts and occlusion
still need visual review.

Use autoPace:false for fixed-rate comparisons. By default sustained processing
pressure or stable boxes slow a burst up to 3x, bounded by 200 ms for rates
above 5 Hz. Motion with headroom restores the requested cadence. Shadow
watches separately use AHK_WATCH_ADAPTIVE. AHK_WATCH_REGIONS=1 lets a single
synchronous edge shadow without follow skip untouched regions for up to
100 ms. Dirty rectangles and both ends of moves count as changes. Uncertain
metadata forces scoring. This skip never applies to acting watches.

### Guarded follow

Start with the no-input shadow recipe. Review fires, calibrate and arm under
the normal lifecycle. Never enable real follow merely to benchmark. Require
explicit authority for the live mouse task and an idle watch list. For a
dry observation of the separate cadence use this request body with a
calibrated color detector, substituting the actual ID.

```json
{"action":"watch","add":true,"intervalMs":10,"watches":[{"id":"preview","det":"REPLACE_ID","shadow":true,"edge":true,"trackMs":0,"ttlMs":5000,"releaseHeld":false,"saveFrames":false,"decisionMs":8,"inputMs":12,"follow":{"maxDecisionMs":32,"confirmFrames":3,"maxStepPx":4}}]}
```

For an authorized acting task only, verify the new server supports lanes,
wait for the preview to end, set shadow=false and dxgiLive=true, supply
requireHwnd and set follow.input to an explicitly calibrated gain and
maxCounts. Do not reuse an example gain. Use one anchored target, no then,
releaseHeld=false, TTL 1–60000 ms. Requires armed state, three reviewed real
fires, zero false fires and matching foreground. Live DXGI uses FreshGuard
and GDI cross-probes with GDI fallback. Acquisition interval has a 4 ms
minimum in this exclusive mode. Actual cadence depends on the machine.
decisionMs (1–100) sets minimum decision spacing except loss resets. inputMs
(4–100) limits dispatch through the existing scheduler. Newer observations
supersede unsent corrections. Stale observations expire after maxDecisionMs
(default lane limit 32 ms). STOP, lease, lock, foreground and detector gates
still apply. Omit the three new watch fields for legacy scheduling.

### Reading daily results

- Compare tools/list schemaBytes and toolCount across host restarts, shortBytes
  and expandedBytes for the same steps, and route successes, learned choices
  and routeMs (sum of sequence round trips). These byte counts exclude host
  framing and subsequent describe calls. They do not measure billed tokens.
- For scans compare transport, sharedFrames, pngB64Bytes, pacedFrames, lost
  and medianBurstFrameP95ms at equal region, model, workers and requested Hz.
  Pacing can increase elapsed time while reducing work per second.
- For live follow inspect vision status during the watch. cleanRegions is
  cumulative. lanes gives DXGI frames, GDI fallbacks, replacements, late and
  rate-limited corrections, sends and frameToMoveP95ms. That histogram starts
  at DXGI present or the start of a fallback capture attempt, ends at mouse
  dispatch, and rounds up to milliseconds (101 means over 100). It excludes
  application response and display latency. A follow-stats summary is written
  to the server's daily agent-YYYYMMDD.log under status.logDir on removal.
  A status sample in the MCP log reflects that instant. Do not add snapshots.
