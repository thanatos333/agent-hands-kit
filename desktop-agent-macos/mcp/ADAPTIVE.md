# Verified navigation and compact views for Windows

This opt-in mode runs in the Python stdio MCP wrapper against Windows desktop-agent
1.16.0 (kit v0.23.0). The folder name is historical. Keep the agent running.
No changes to native reflexes, raw request, the CLI or PC Bridge. Use a separate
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

## Local vision, GPU tracking and parallel recognition

Windows の標準インストール済み環境では、作業中の AHK ジョブを終了し、
信頼できるリポジトリのルートで以下を実行します。PC の Codex にこの作業を
依頼する場合も同じです。カスタム環境は下の手動設定を使ってください。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Install-Vision.ps1 -Codex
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
three defaults. Explicit environment values override it. Remove that marker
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
