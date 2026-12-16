# desktop-agent — desktop GUI agent

A tool for operating the real desktop of the user's Windows PC (the logged-in session) the way a browser tool works:
"look (screenshot / snapshot) → operate a named element".
Designed, implemented and smoke-tested on a real machine on 2026-11-11.

## Architecture (two layers)

An SSH session runs in Windows session 0, so it cannot see or click the user's interactive desktop.
That is why the agent is split in two.

- **Resident server**: `desktop-agent.exe serve`
  - Runs from the scheduled task `AronaDesktopAgent` (starts at logon, in the interactive session = session 1,
    highest privileges). Shows a tray icon while it runs.
  - Listens on `http://127.0.0.1:8791/` only (never opened to the outside; `DESKTOP_AGENT_PORT` changes it for a test instance). Authenticated by the `X-Token` header
    (the token is `%USERPROFILE%\tools\desktop-agent\token.txt`, with an ACL for its owner only).
  - Desktop operations are serialized by a single lock, and every response returns the measured `elapsedMs`.
  - `timeBeginPeriod(1)` raises the timer resolution; precise waits use a sleep + spin hybrid.
- **CLI client**: subcommands of the same exe (`desktop-agent.exe status` etc.).
  It reads the token, sends HTTP to localhost and prints the JSON to stdout as is.
  It works the same over SSH (a cloud AI) and from an on-PC AI's `tools\desktop.ps1` (a pass-through wrapper).

Implemented in C# / .NET 10 (the most reliable way to use UI Automation, SendInput and GDI capture).
Deployed as a single-file exe at `%USERPROFILE%\tools\desktop-agent\desktop-agent.exe`.
The full source is in this folder. To update, rebuild with
`dotnet publish -c Release -o %USERPROFILE%\tools\desktop-agent`
and restart the resident task.

## Commands (all answer in JSON)

| Command | What it does |
|---|---|
| `ping` / `status` | Liveness / state (session, lock state, input desktop, seconds without input, memory use) |
| `idle` | Seconds since the user's last input (is someone using the PC right now?) |
| `monitors` | Monitor layout, real DPI and scale |
| `windows` / `focus <hwnd\|title>` | List visible windows / bring one to the front |
| `launch <exe/app name>` | Start an app in the interactive session (file names can also be resolved via cmd) |
| `screenshot [--window h] [--element id] [--region x,y,w,h] [--format png\|jpg] [--quality n] [--scale s]` | Capture the screen / a window / an element / a rectangle. Returns the saved path and the measured `captureMs`. Saved under `...\desktop-agent\shots\` |
| `snapshot [hwnd] [--max n] [--region x,y,w,h] [--diff]` | Return the UI Automation tree pruned to interactive elements (see below) |
| `click / double_click / right_click <id \| x y>` | For elements, the Invoke/Toggle pattern is used first; otherwise a coordinate click |
| `setvalue <id> <text>` / `scrollintoview <id>` | Set a value (direct input into a field) / scroll an element into view |
| `type <text>` | Unicode text input (SendInput, surrogate pairs supported) |
| `key <chord>` | e.g. `ctrl+s`, `alt+f4`, `vk:0x73`, `scan:0x3B` |
| `keydown / keyup <key>` | Press and release keys separately (modifiers or any key) |
| `hold <key> <ms>` | Hold a key for the given milliseconds. Returns the measured time and the error |
| `sequence --file steps.json` (or `--json`) | Run several steps precisely inside the server. Each step is `{"do":..., "delay":ms to wait first}`; returns the measured start time and duration of each |
| `mouse <x> <y>` / `mouserel <dx> <dy>` / `mousepath <x> <y> <ms>` / `drag <x1> <y1> <x2> <y2> [ms]` / `scroll <dx> <dy> [x y]` | Mouse absolute / relative / timed interpolated move, drag, wheel |
| `raw <down\|up> <vk> / scan:<code>` | One raw SendInput event (any VK / scan code, for cases the higher-level commands do not cover) |
| `clipboard get / set <text>` | Read and write the clipboard |
| `paste <text> / paste --file <f>` | [v1.1] Set → read back and verify → Ctrl+V, all inside the server (prevents cross-session accidents) |
| `click --ixy x,y --img WxH` | [v1.1] Give coordinates in an image (a downscaled screenshot) and the server converts them to real pixels |
| `stop` | Shut the server down safely (restart the task to bring it back) |
| `version` | [v1.4] Client version and paths (logs / shots / whether the token exists). Answers even while the server is stopped |
| `close <hwnd\|title> [--expect-process p] [--expect-title t] [--timeout ms]` | [v1.4] Close a named window with WM_CLOSE. Uses no keystrokes, so it needs no focus and cannot hit another window. An unsaved-changes dialog is reported as `CLOSE_BLOCKED` and never answered on its own |
| `focus <hwnd> --strict` | [v1.4] `FOCUS_FAILED` if the window could not be brought to the front. Sends nothing if it is already in front |
| `wait-stable [--rect x,y,w,h \| --window w] [--stable ms] [--timeout ms]` | [v1.4] Wait until drawing in a region stops (instead of a fixed sleep). Times out with `WAIT_TIMEOUT` |
| `windows [--process p] [--title t]` | [v1.4] Filter the list |
| `paste ... [--verify strict\|lenient] [--fallback none\|type]` | [v1.4] Read-back retries, refusal with a reason (`code`), automatic switch to typing. See below |
| `look [--window w] [--rect x,y,w,h] [--ocr [--lang ja]] [--elements n] [--windows n]` | [v1.5] Text-first observation in one call: front window, other windows, focused element, named controls (clickable ids), and with `--ocr` the OCR lines of the window/rect |
| `wait-for <condition> [--timeout ms] [--not]` | [v1.5] Wait until a condition holds: `--window-exists` / `--window-gone` / `--fg-title` / `--process` / `--uia-text` / `--text [--rect]` (OCR) / `--pixel x,y,#RRGGBB[,tol]` / `--cond '<json>'`. Timeout → `WAIT_TIMEOUT` with `observed` and a small `failShot` |
| `screenshot ... --changed [--reset] [--tol n] [--min-pixels n]` | [v1.5] Only the box that changed since this owner's last `--changed` shot of the same scope; no change → no image |
| `sequence ... [--quiet]` | [v1.5] Steps may carry `settle` (wait until still); conditions gain `windowExists` / `windowGone` / `text` (OCR) / `not`; a failure returns `code` + `failShot`; `--quiet` returns only `{ok,executed,totalMs}` |
| `detector add <id> --rect x,y,w,h [--kind template\|color] ...` | [v1.6] Define a named screen test. `template`: normalized cross-correlation of a picture (`--template-rect` captures it now, or `--template f.png`), optionally on closeness to a text color (`--key-color`) and minus a look-alike (`--lookalike`). `color`: fraction of pixels near `--color` |
| `detector sample <id> pos\|neg [--file img --origin x,y]` / `detector calibrate <id>` | [v1.6] Store labelled samples (default: captured live, the same path the watcher uses), then calibrate. **Fire rights only if every positive beats every negative by `--min-margin` (0.05)**; the threshold is the midpoint |
| `detector probe [id ...]` / `detector list` / `detector remove <id>` | [v1.6] Scores now / definitions with calibration summaries / remove |
| `watch '<json>' [--add] [--interval ms]` / `watch clear` | [v1.6] Arm server-side reflexes: when a detector fires, release held keys, cancel the running plan, wait `settleMs`, press `then`. Checked every ~15 ms, independent of the caller |
| `plan '<json steps>' [--cancel]` | [v1.6] Asynchronous timed keys (`["w:300", {"key":"b","ms":80,"at":400}]`); returns at once. A newer plan or a firing watch supersedes it; held keys are always released |
| `events [--since n]` / `watch-status` / `release-all [--clear-watches]` | [v1.6] What fired (with the keys sent), was blocked or saved frames / armed watches, tick cost, last scores, held keys / let go of everything |
| global `--compact` | [v1.5] Token-saving output (also `DESKTOP_AGENT_COMPACT=1`): one line, Japanese printed as is in UTF-8 instead of `\uXXXX`. Without it the output is unchanged (indented, escaped) |

### Reference generated from the code (v1.7)

`desktop-agent capabilities` prints all of this as JSON, offline; `capabilities --task "<words>"` narrows it to what a
task needs. The tables below are generated from the same data (`check-docs.ps1` verifies them), so they cannot drift.

<!-- generated:commands -->
| Command | Use when | Gates | Since |
|---|---|---|---|
| `version` | check client version and paths (works offline) |  | 1.0 |
| `capabilities [--task "words"] [--command name] [--code CODE] [--markdown commands\|errors]` | find the commands and recipes for a task; look up an error code (works offline) |  | 1.7 |
| `status` | server version, elevation, lock state, paths |  | 1.0 |
| `monitors` | screen layout and DPI |  | 1.0 |
| `windows [--process name] [--title text]` | list windows with hwnd, process, window rect and client rect |  | 1.0 |
| `look [--window w] [--rect x,y,w,h] [--ocr [--lang ja]]` | text-first observation of what is on screen, before any screenshot |  | 1.5 |
| `screenshot [--window w \| --client w \| --rect x,y,w,h] [--out p] [--format png\|jpg] [--scale s] [--changed] [--inline [--save]] [--image-out p]` | look at pixels; --changed returns only what changed; --inline returns the image as Base64 (1.7.1) |  | 1.0 |
| `snapshot [window] [--depth n] [--max n] [--region x,y,w,h] [--diff]` | UIA controls of a normal app (clickable element ids) |  | 1.0 |
| `pixel x y` | color of one screen point |  | 1.0 |
| `histogram [--rect x,y,w,h \| --window w] [--top n]` | dominant colors of a region (state check, key color for a detector) |  | 1.4 |
| `find-image --file t.png [--region r \| --window w] [--threshold 0.85]` | locate an element by its picture (one-off; for repeated fast checks use a detector) |  | 1.0 |
| `find-text <text> [--region r \| --window w] [--lang ja-JP]` | locate visible text by OCR |  | 1.0 |
| `wait-stable [--rect r \| --window w] [--stable ms] [--timeout ms]` | wait until a region stops changing (instead of sleeps) |  | 1.4 |
| `wait-for --window-exists t \| --window-gone t \| --fg-title t \| --text t \| --pixel x,y,#RRGGBB [--timeout ms] [--not]` | wait until a condition holds (window, text, pixel) |  | 1.5 |
| `focus <hwnd\|title> [--strict]` | bring a window to the front | lease | 1.0 |
| `close <hwnd\|title> [--expect-process p] [--expect-title t]` | close a window safely (no keyboard, no focus needed) | lease | 1.4 |
| `click <elementId> \| click --xy x,y \| click --anchor w --rel dx,dy [--button b] [--count n]` | click a control or a point | lease hwnd | 1.0 |
| `type <text>` | type Unicode text | lease hwnd | 1.0 |
| `paste <text> \| paste --file f [--verify strict\|lenient] [--fallback type]` | enter long text through the verified clipboard | lease hwnd | 1.4 |
| `key <chord>` | press a key or chord (ctrl+s) | lease hwnd | 1.0 |
| `hold <key> <ms>` | hold a key for an exact time (blocks until done) | lease hwnd | 1.0 |
| `move x y \| move dx dy --rel [--steps n] [--interval-ms ms]` | move the cursor to a screen point; --rel sends a raw relative delta (game camera look, works with a hidden cursor); --steps n (1.7.1) splits it into n parts sent --interval-ms apart (default 10; n<=1000, total<=10 s) for smooth, even turns | lease hwnd | 1.0 |
| `raw '<json events>' \| raw --file f.json` | low-level SendInput events when no command fits, e.g. holding a mouse button: {"kind":"mouse","flags":f,"dx":n,"dy":n,"data":n} with MOUSEEVENTF bits (1 move relative, 2/4 left down/up, 8/16 right down/up, 0x800 wheel by data, 0x8000 absolute: pixel "x"/"y" are converted); {"kind":"key","vk":n\|"scan":n,"flags":n,"down":true\|false} | lease hwnd | 1.0 |
| `mouse-stream dx dy [--step n] [--interval-ms ms] [--button none\|left\|right\|middle] [--pre-ms ms] [--post-ms ms] [--no-coalesce]` | 1.7.2: press a button (optional), stream relative mouse deltas of at most --step counts (default 4) every --interval-ms (default 8), release the button, all in one action (sequence/step can use it as {"do":"mouse-stream","dx":n,"dy":n,...}); for apps that read the mouse's movement itself (raw input / DirectInput, e.g. an orbit camera dragged with a held button) where move/drag do nothing. --pre-ms/--post-ms (default 50) hold the button before/after the motion; <=5000 events, <=15 s | lease hwnd | 1.7.2 |
| `sequence <json> \| sequence --file f [--dry-run] [--quiet] [--inline]` | a timed batch of steps with checks, executed server-side | lease hwnd | 1.0 |
| `step ['<json steps>' \| --file f] [--client w \| --window w \| --rect x,y,w,h] [--settle-ms n \| --stable ms --timeout ms \| --no-settle] [--scale s] [--image-out p]` | act, settle, capture in ONE request: the low-latency loop for remote/game control (inline JPEG) | lease hwnd | 1.7.1 |
| `plan '<json steps>' [--cancel]` | asynchronous timed keys (returns at once); a newer plan or a firing watch supersedes it | lease hwnd | 1.6 |
| `release-all [--clear-watches]` | release every key a plan holds (and disarm watches) | lease | 1.6 |
| `watch '<json array>' \| watch --file f [--add] [--interval ms] \| watch clear` | react in milliseconds when a detector fires: press keys, shadow-trial a detector, check an expected outcome ("expect":{"det":d,"withinMs":2000,"minScore":0.5 if d is not calibrated yet}); "edge":true fires once per appearance (default for shadow) | lease | 1.6 |
| `watch-status` | armed watches, best score so far, tick cost |  | 1.6 |
| `events [--since n]` | what watches did: fire, outcome, watch-expired, frames, anchor-lost, plan-aborted |  | 1.6 |
| `detector add <id> --meaning "..." [--not-meaning "..."] [--anchor process] --rect x,y,w,h [--recipe r] [--kind template\|color] [--template-rect r] [--key-color #RRGGBB] [--color #RRGGBB]` | define a screen test (rect client-relative with --anchor) |  | 1.6 |
| `detector sample <id> pos\|neg [--file png --origin x,y] [--undo]` | store a labelled sample (live capture by default); --undo moves the newest one aside |  | 1.6 |
| `detector calibrate <id> [--min-margin m] [--min-samples n]` | set the threshold; checks the margin and a held-out third of the samples |  | 1.6 |
| `detector probe [id ...]` | score detectors on the live screen now |  | 1.6 |
| `detector list` | one line per detector: state, meaning, margin, next |  | 1.6 |
| `detector show <id>` | one detector's full card: state and why, meaning, anchor, calibration, shadow, outcomes, next |  | 1.7 |
| `detector status <id>` | where the detector is in the build flow and the next command |  | 1.7 |
| `detector verify <id>` | re-check a stale detector with samples from the current environment |  | 1.7 |
| `detector review <id> [--mark seq=real\|false,...]` | label shadow-trial fires; zero false fires (and 2+ real) -> armed; marked fires become samples |  | 1.7 |
| `detector arm <id> --force --reason "..."` | a human decision to arm without a shadow trial (recorded) |  | 1.7 |
| `detector record <name> (--det id \| [--anchor p] --rect x,y,w,h) [--every ms] [--for s]` | record frames of a region during real work: is the thing visible at all, and how often? |  | 1.7 |
| `detector recordings` | list recordings |  | 1.7 |
| `detector suggest --from png [--point x,y] [--origin x,y] [--anchor p]` | propose rect, template rect and key color from one positive frame |  | 1.7 |
| `detector label <recording> --det id [--apply]` | score a recording with a draft detector, contact sheet + labels.json (hardest first); --apply imports the labels as samples |  | 1.7 |
| `detector report` | a self-contained HTML page of the registry for humans (in the shots folder) |  | 1.7 |
| `detector export <id> --out f.zip` | pack a detector (definition, template, samples, calibration) for another PC; rights never travel |  | 1.7 |
| `detector import <f.zip> [--as id] [--replace]` | unpack a detector; it arrives sampled and must calibrate and shadow-trial here |  | 1.7 |
| `detector remove <id>` | forget a detector (its folder stays) |  | 1.6 |
| `lease acquire [--ttl s] \| lease release [--force] \| lease status` | hold the desktop exclusively for a while |  | 1.3 |
| `launch <app> [--args "..."] (or --args="--x y")` | start a program | lease | 1.0 |
| `stop-server` | stop the resident server |  | 1.0 |
<!-- /generated:commands -->

Warnings (`warnings[]` in successful responses, each with `message` and `next`) and the reasons a watch fire can be blocked:

<!-- generated:warnings -->
| Warning `code` | Meaning |
|---|---|
| `UNANCHORED` | absolute screen rect: breaks when the window moves |
| `NO_NOT_MEANING` | the detector does not say what a fire does not prove |
| `MARGIN_WEAK` | calibration margin below twice the minimum |
| `NO_HARD_NEGATIVES` | every negative is easy: look-alikes were not sampled |
| `JPEG_SAMPLE` | a sample came from a JPEG file (lossy: scores shift) |
| `JPEG_SAMPLES` | calibration used JPEG samples |
| `MIXED_ENVIRONMENT` | samples from a different screen/window environment |
| `REARM_NEEDED` | recalibration reset the shadow trial |
| `ARMED_WITHOUT_SHADOW` | armed by a human without a live trial |
| `ACTING_ON_CALIBRATED` | an acting watch on a detector without a shadow trial (allowCalibrated) |
| `NO_EXPECT` | an acting watch without an expected outcome |
| `NO_SETTLE` | an acting watch presses without settling first |
| `OUTCOMES_UNCONFIRMED` | many fires did not lead to the expected result |
| `EXPECT_PROVISIONAL` | outcomes use a provisional minScore (the success detector is not calibrated yet) |
| `SAMPLE_LOOKS_POSITIVE` | a negative sample scores like a positive (the thing may still be on screen) |
| `SAMPLE_LOOKS_NEGATIVE` | a positive sample scores below the threshold |
| `blocked: DETECTOR_NO_FIRE_RIGHTS` | calibration failed meanwhile |
| `blocked: DETECTOR_NOT_ARMED` | the detector lost its armed state (recalibrated) and the watch has no allowCalibrated |
| `blocked: AGENT_STOPPED` | STOP file present |
| `blocked: DESKTOP_LEASED:<holder>` | another owner holds the lease |
| `blocked: DESKTOP_LOCKED` | the desktop is locked or on the secure desktop |
<!-- /generated:warnings -->

The error codes are in [AGENTS.md, section 5](../../AGENTS.md#5-error-codes-desktop-agent).

### v1.7.2 (2026-12-15) — mouse-stream: relative mouse deltas with a held button, in one action

Some apps read the mouse's movement itself (raw input / DirectInput deltas), not the cursor position: an orbit
camera dragged with a held button, for example. `mouse-stream` presses a button (optional), streams relative
`MOUSEEVENTF_MOVE` deltas of at most `--step` counts every `--interval-ms`, and releases the button, all in one
action, so the button is never left held between requests (it is released in a `finally`, even on failure).

```
desktop-agent mouse-stream 400 0 --button right                 # turn an orbit camera: 100 x 4 counts, 8 ms apart
desktop-agent mouse-stream -300 120 --step 2 --interval-ms 4 --button left --pre-ms 100 --post-ms 100
```

- Defaults: `--step 4`, `--interval-ms 8`, `--button none`, `--pre-ms 50` / `--post-ms 50` (button held before the
  first and after the last delta). `--no-coalesce` adds `MOUSEEVENTF_MOVE_NOCOALESCE`, so a raw-input reader gets one
  message per event (otherwise Windows may merge them; the total is the same).
- The parts sum exactly to `dx, dy`; at most 5000 events and 15 s, else `BAD_ARGUMENT` and nothing is sent.
- As a sequence / step / plan step: `{"do":"mouse-stream","dx":400,"dy":0,"button":"right"}`. Skipped in dry-run.
- `move` and `raw` are unchanged.

### v1.7.1 (2026-12-04) — act and look in one round trip (low-latency stage 1)

A remote caller (another machine over an SSH tunnel, say) used to need three exchanges per control cycle:
`sequence` → `wait-stable` → `screenshot` → then fetch the image file. 1.7.1 folds that into one request and
returns the image in the response.

- `screenshot --inline` returns the image as Base64 in `data.image` (with `mime` and `imageBytes`), no file
  unless `--save`. Over the HTTP API: `{"action":"screenshot","inline":true,"format":"jpg","scale":0.5}`.
- `sequence --inline` adds the receipt (as JPEG q80) in `receipt.image` and, on failure, `failShotImage`.
- **`step`** = optional sequence steps → settle → capture, in one request:

  ```json
  {"action":"step",
   "steps":[{"do":"hold","key":"w","ms":400}],
   "settle":{"ms":120},
   "shot":{"client":"GenshinImpact","scale":0.5,"quality":80}}
  ```

  - `settle`: omitted = wait until the shot region is still for 200 ms, give up after 1000 ms;
    `false` = none; a number or `{"ms":n}` = fixed wait (0–10000); `{"stableMs","timeoutMs"[,"rect"|"client"|"window"]}`
    = wait for stillness of that region. A stillness timeout is **not** an error: the shot is taken anyway and
    `settle.stable` is `false`.
  - `shot`: `rect` / `client` / `window` (default: whole virtual screen), `format` (jpg), `quality` (80),
    `scale` (0.5), `inline` (true), `save` (false unless inline is false). Bad values give `BAD_ARGUMENT`
    (nothing is silently clamped).
  - Response: `sequence` (`{executed,totalMs}`, the full report with `verbose:true` or on failure),
    `settle`, `shot` (`scope`, `x`, `y`, `srcWidth`, `srcHeight`, `width`, `height`, `captureMs`, `image`, `mime`,
    `imageBytes`), `totalMs`. A failed step puts `error`/`code`/`failedAt` at the top, skips the settle and still
    captures, so you see the state the failure left.
  - `step` is an input action: it takes the focus lease and honours `--hwnd` like `sequence`.
  - CLI: `desktop-agent step '[{"do":"key","keys":"esc"}]' --client Notepad --settle-ms 100 --image-out f.jpg`
    (`--image-out` decodes the image client-side and puts `imageFile` in its place).
- **Games:** a game scene never holds still (the exact-hash stillness check sees every frame change), so the default
  settle will always time out (1 s wasted). Use a fixed `settle {"ms":n}` or a stillness `rect` on a static HUD part.
- Inline images over 8 MiB are saved to a file instead and the response carries `path` and a `warning`. A
  half-scale JPEG of a 2560×1440 screen is about 50–150 KB (Base64 adds a third).
- **Pitfall (SSH tunnel):** when the token is read over SSH (`ssh host type token.txt`), the line ends in CR. A CR
  inside the `X-Token` header makes Windows http.sys reject the request with **400 before it reaches the agent**
  (nothing in the agent log). Strip it: `TOKEN=$(ssh host type ...token.txt | tr -d '
')`.

### v1.7 (2026-12-03) — a new agent can build its own reflexes

v1.6 gave agents reflexes; building a good detector still took an expert. v1.7 makes the build flow something an agent
can follow by reading responses only. Design and the evidence behind each piece (E1–E11, from the 2026-12 real-time
prototype): [`design/ai-onboarding.md`](../../design/ai-onboarding.md).

- **One source of truth.** `capabilities` (offline) lists every command with usage, gates and error codes, every error
  code with its meaning and next step, warning codes and recipes; `--task "<words>"` returns only what is relevant.
  Every coded error now carries `next` (a command to run) and `see` (`capabilities --code X`).
- **Detectors have a lifecycle and a meaning.** `draft → sampled → calibrated → shadow → armed`, and `stale`.
  `detector add` needs `--meaning` ("the [E] Enter prompt is on screen") and takes `--not-meaning` ("that pressing E
  now works"): the prototype's costliest error was a wrong meaning, not a wrong pixel (E3). `detector show` (card),
  `detector status` (where in the flow) and `detector list` (one line each) always end with the literal next command.
- **Calibration checks held-out samples.** Every third sample is held out; the threshold set on the rest must also
  classify them. Warnings: weak margin, no hard negatives (no look-alike sampled), JPEG samples, mixed environments.
- **Acting needs a live trial.** A calibrated detector may run a **shadow watch** (`{"det":id,"shadow":true}`): it never
  presses anything, saves the detector crop and frames of every fire. `detector review <id>` lists them; the agent marks
  each fire `real` or `false` (marked fires become samples: a false fire is the hardest negative there is). No false
  fire and at least 2 real ones → `armed`. Acting watches need `armed`, or `"allowCalibrated":true` (a warning), or a
  human's `detector arm <id> --force --reason "..."`. 1.6 detectors keep working unchanged (marked `unanchored`).
- **Window anchors.** `--anchor <process>` makes the rect relative to that window's client area; the watcher follows
  the window every tick, and while it is closed or minimized the detector is idle instead of scoring whatever is there.
  `windows` now shows each window's `client` rect, and `screenshot --client <process>` captures exactly the client area,
  so image pixels are anchor coordinates. Each calibration stores an environment fingerprint (monitor layout and DPI,
  client size, the app's file version); a change makes the detector `stale` (no rights, the change named) until
  `detector verify` passes on a fresh positive and negative sample.
- **Did the reflex achieve anything?** A watch may declare `"expect":{"det":"inside","withinMs":2000}`; every fire is
  followed by an `outcome` event, `confirmed` (with latency) or `unconfirmed` (with the best score seen and the frames
  to look at). With a success detector that is not calibrated yet, `"minScore"` makes outcomes `provisional`; a
  provisional `unconfirmed` also reports `seenColors` (what the success area really shows), because a guessed success
  color is the usual mistake. `detector show` counts them and warns when many fires do nothing (E6: 9 of 17 fires in the prototype).
  A watch that runs out without firing writes `watch-expired` with its best score; a plan superseded before it pressed
  anything writes `plan-superseded`.
- **Guided build.** `detector record` collects frames of a region during real work (is the thing visible at all? E4);
  `detector suggest --from <frame> --point x,y` proposes rect, template and key color (E10); `detector label` scores a
  recording with a draft detector and writes a contact sheet with the highest-scoring frames first, where the hard
  negatives are (E5), and `--pos 1-5 --neg 6-30` imports the ranks as samples.
- **Recipes** (embedded, no app pixels): `text-prompt`, `hud-indicator`, and two that say *not* to build a pixel
  detector: `dialog-appeared` (wait for the window) and `region-changed` (`screenshot --changed`, `wait-stable`).
  `detector add --recipe text-prompt ...` fills kind and defaults.
- **For humans and other PCs.** `detector report` writes one self-contained HTML page of the registry (cards with
  template, sample thumbnails, state, outcomes) under `shots\`. `detector export <id> --out f.zip` / `detector import`
  move a detector; rights never travel (it arrives `sampled`).
- **CLI.** `--name=value` for any option (so `launch app --args="--seed 3"` works), and `--owner` / `--hwnd` /
  `--compact` may come before the command (both were stumbling blocks in the v0.6 onboarding trials).

Tested end to end on the kit's test app ([`components/reflex-gym`](../reflex-gym/)) on a test instance, 2026-12-03:
37 of 37 checks (suggest → add with recipe/anchor/meaning → samples → calibrate with held-out check → shadow trial →
review → armed → acting watch with `expect`: E pressed by the server 0.7 s after settling, outcome `confirmed` 714 ms
later, the app's own log says `entered`; `watch-expired`; record → label → import; report; export/import; the window
jumps and the anchored detector still scores 1.0 at the new place; window closed → no score), plus stale → refused →
verify → armed again. The six checks added after the onboarding trials cover `sample --undo`, edge-triggered shadow
watches, provisional `expect` (confirmed, and a wrong color guess answered with `seenColors`). Onboarding trials (fresh
agents, the gym window jumping every 25 s): v0.6 needed 249–483 s, v0.7 193–204 s, and all four v0.7 agents reached
`armed` through the shadow trial.

### Windows watch performance

During a watch tick, detectors with exactly the same resolved screen rectangle share one capture.
Different or partially overlapping rectangles still use separate GDI captures. Each tick starts fresh.
The watcher sleeps while no watches are registered. Color and template scoring reuse temporary
pixel arrays. Calibration, foreground checks, STOP, leases and shadow review still apply.

By default `--interval 15` waits 15 ms **after** processing. To try a target period instead, set
`$env:AHK_WATCH_PERIODIC = '1'` in PowerShell **before starting the Windows server in that environment**.
Setting it on a CLI client does not change a running server. Remove the variable and restart the
server to revert. The existing 10–1000 ms interval range applies in both modes.

For a 15 ms interval and 9.2 ms of work, periodic mode requests 6 ms of sleep. Overruns yield at
least 1 ms and never trigger catch-up bursts. Windows scheduling may add delay. Test with shadow
watches first, since higher sampling rates can increase CPU use and change how often a watch fires.
To measure observed frequency, divide the change in `watch-status.ticks` by elapsed seconds over
a steady run. `tickMsMean` excludes sleep. Neither measurement includes the app's response to input.

From the repository root on Windows with .NET 10, run
`dotnet run --project tests/reflex-tick -c Release`. This offline test uses synthetic bitmaps,
never sends input, and reports managed allocations and p50/p95/p99 for color scoring alone.

### v1.6 (2026-12-03) — reflexes: react while the model is still thinking

A model's decide-act cycle takes seconds. In a real-time app that is too slow for things that are on screen for half a
second: a prompt that appears while a character walks past a hatch, a button that is enabled only briefly. v1.6 lets the
agent arm **reflexes** in the server: "when this is on screen, press these keys", checked every ~15 ms, while the model
keeps planning. Design and numbers come from a real-time control prototype (2026-12, a Python stand-in with the same
design, driving a game's EVA re-boarding task from a resident model loop); the pattern and its lessons are in
[`patterns/reflex-watch.md`](../../patterns/reflex-watch.md).

- **Only calibrated detectors may act.** A detector is a named screen test that returns a score. `detector calibrate`
  scores the stored positive and negative samples; the detector gets **fire rights** only if the lowest positive beats
  the highest negative by the margin (default 0.05, at least 3 samples each), and its threshold is set to the midpoint.
  A watch that would press or release keys on a detector without fire rights is refused (`DETECTOR_NO_FIRE_RIGHTS`);
  a notify-only watch (`"releaseHeld":false`, no `then`) is allowed, for logging. Changing a detector drops its rights.
- **Calibrate on the live path.** `detector sample` captures the rect from the live screen by default, exactly as the
  watcher sees it. Samples from files are accepted, with a warning for JPEG: in the prototype the same on-screen line
  scored 0.83 from a JPEG crop and 0.685 raw, so a threshold set on JPEG samples silently missed live prompts.
- **Settle before acting.** On fire, a watch by default releases every key a plan holds and cancels the running plan,
  then waits `settleMs` before its own keys. In the prototype, pressing the board key while the character was still
  moving boarded on 12 of 23 fires; releasing and waiting 250 ms first boarded on 8 of 10 (all runs that reached the
  hatch). Small samples, not yet statistically significant (p≈0.25), but the mechanism costs ~0.25 s and nothing else.
- **Same gates as direct input, checked at fire time.** Arming a watch or a plan is an input action (lease, `--hwnd`).
  When a watch fires it re-checks the STOP file, the lease (another owner's lease blocks it) and the lock state; a blocked
  fire is an event with `blocked`, and nothing is pressed. `requireFg` / `requireHwnd` limit it to one window.
- **Everything is an event.** `events --since n` returns fires (score, threshold, the exact keys sent, the plan id),
  blocked fires, aborted plans and saved frames. With `"saveFrames":true` the foreground window (or `frameRect`) is
  saved at the fire and 0.5 s / 1.5 s after, half-scale JPG, under `shotsires\`: in the prototype these frames showed
  why fires failed (the character was still moving or in the air), which the logs alone could not.
- **Plans** are the model's chunk of input: `plan '["w:800", "a:200@300"]'` returns at once and runs server-side.
  A newer plan supersedes the older one (nothing new is pressed by it; what it holds is still released on time).
  `--hwnd` makes each press check that window is still in front, else the plan stops (`plan-aborted` event).
- **A minimal loop:** the model observes, sends `plan` (its next 1-2 s of input) and `watch` (what to do the instant
  the thing it is waiting for appears), then observes again; `events` tells it what happened in between. Success is
  confirmed by a detector (for example a "now inside the vessel" HUD element), never by the model saying so.

Measured on the author's PC (2026-12-03, 2560×1440, test instance on its own port, against the game window):

| What | Result |
|---|---|
| One watcher tick, template detector (520×170 region, 128×24 color-keyed template) | mean 9.2 ms, max 13.7 ms over 110 ticks; with `--interval 15` a tick every ~27 ms |
| One watcher tick, color detector (130×16) | ~12 ms (screen capture dominates) |
| Calibration of that template detector on 7 positive / 200 negative recorded frames (40 of them the hardest look-alikes) | lowest positive 0.489, highest negative 0.324, margin 0.165 → fire rights, threshold 0.406 |
| Live: plan holding W, watch armed on a true detector with `then:["d:300"], settleMs:250` | fired on the first tick; W released, D pressed 250 ms later; `held` empty afterwards; three frames saved |
| Arming a watch on a detector whose calibration failed / while another owner holds the lease | refused: `DETECTOR_NO_FIRE_RIGHTS` / `DESKTOP_LEASED` |

Detectors live in `<baseDir>\detectors\` (`detectors.json`, one folder per detector with its template and samples), so
they survive restarts. Screen capture is GDI (`CopyFromScreen`), as for screenshots; keep detector rects small.
Watches and plans do not take the desktop lock that `sequence` holds: do not run a long `sequence` while reflexes are armed.

### v1.5 (2026-11-29) — fewer round trips, fewer images

The model's decide-act cycle (seconds per round trip) and images (tokens by pixel count, and they stay in context) are the
real cost of GUI work, not the input itself. v1.5 lets an agent verify without looking, and look without an image.

- **Verification inside the action** (`sequence`): `expect` / `precond` / `checkpoint` already existed; v1.5 adds the condition keys
  `windowExists`, `windowGone`, `text` (Windows OCR in `textRect`, default the front window), `not`, and a per-step `settle`
  (wait until the screen is still, instead of a fixed `delay`). A failed check stops the sequence and returns `code`
  (`EXPECT_FAILED` / `PRECOND_FAILED` / `CHECKPOINT_FAILED` / `SETTLE_TIMEOUT` / `STEP_FAILED`) and `failShot`: a half-scale JPG of
  the area the check looked at (else the front window). `--quiet` makes a success answer just `{ok,executed,totalMs}`.
- **`wait-for`**: the same condition language as a standalone wait (default 5 s, polled every 150 ms).
- **`screenshot --changed`**: keeps the last frame per owner and scope in memory; returns the bounding box of what changed
  (tolerance 24 per channel, changes under 24 pixels ignored), or no image when nothing changed. The first call is the baseline.
- **`look`**: front window with its rectangle, up to 8 other windows (one line each), the focused element (type, name, value),
  up to 25 named controls as one-line strings with ids `click` accepts, and with `--ocr` the OCR lines with their screen positions.
  When UI Automation sees no named control (custom-drawn UIs such as painting apps), it says so and suggests `--ocr`.
- **OCR of small regions**: regions under 200 px on a side are enlarged (2–4×, with a margin) before OCR. Without it, 13 px UI text
  in a 32 px strip was not found (`find-text` and the `text` condition both benefit).
- **Output**: `--compact` prints one line and writes Japanese and quotes as themselves instead of `\uXXXX` (one escaped
  character cost about six characters). It is opt-in: the default output is the v1.4 format, because scripts that decode
  stdout with a legacy code page would garble raw UTF-8.
- **Second instance for testing**: `DESKTOP_AGENT_PORT` and `DESKTOP_AGENT_DIR` (both client and server) run a separate server with
  its own port, token, logs and shots, beside the installed one. Unset = unchanged behavior.

The v1.5 column was measured on the author's PC (2026-11-29, 2560×1440, a WinForms test window).
The "before" column is the usual call pattern without these features, estimated, not measured:

| Task | Before (look after each step) | v1.5 (measured) |
|---|---|---|
| Click a box, type, press a button, check that a dialog opened, a status text appeared and a panel turned green | about 7 calls including 2 screenshots (full screen ≈ 1,800 image tokens each; window ≈ 220) | **1 call, 0 images, 1.0 s**, answer ≈ 150 characters |
| Same check when it fails | a screenshot to find out why | `code` + text `observed` + a 135×35 `failShot` (≈ 6 image tokens) |
| "Did typing change anything?" | window screenshot 520×320 (≈ 220 tokens) | `--changed`: 389×39 crop (≈ 20 tokens); no change → no image |
| "What is in front / what has focus?" (Claude desktop app) | `snapshot` 2,558 characters, or a screenshot | `look` 472 characters, 0.23 s |

Image tokens are estimates from Claude's rule of thumb (width × height ÷ 750 after shrinking to fit 1568 px).

### v1.4 (2026-11-28) — fixes so that any agent gets the same result

From a field test by another agent (Gemini) and the author's reproduction tests. Pen (v1.3) and sequence handling were not touched.

- **Fewer paste refusals, and a reason when it refuses**: the read-back is retried up to 6 times (about 0.9 s). A refusal returns
  a `code` (`PASTE_READBACK_UNREADABLE` / `PASTE_CLIPBOARD_OVERWRITTEN` / `PASTE_READBACK_MISMATCH` / `PASTE_CLIPBOARD_BUSY`)
  and a `detail` (attempts, characters read, first mismatching position, the process that owns the clipboard), and presses no key at all.
  With `--fallback type` it types the same text instead of refusing. `--verify lenient` accepts "could not read" and "only the line endings differ".
  However, **if the clipboard was overwritten with a different text, it refuses in every mode** (the clipboard sequence number taken right after our own write is checked just before Ctrl+V).
- **Ctrl+V that silently does nothing**: if a program opens the clipboard for a moment whenever it changes, a Ctrl+V sent right then is silently ignored.
  The read-back succeeds, but the input box stays empty (reproduced on 2026-11-28). The fix waits for the clipboard to be free before pressing (default 80 ms, `--settle-ms`).
  Measured: without the wait 2 of 45 attempts did nothing; with it 45 of 45 succeeded.
- **focus ate the next keystroke**: as a workaround for bringing windows to the front, a bare Alt was tapped, which put the receiving window into menu mode,
  and the next key was lost (a missing first typed character, an ignored Ctrl+V). Two fixes:
  - Nothing is sent to a window that is already in front.
  - When bringing a window forward is needed, an unassigned key (VK 0xE8) is pressed while Alt is held.
- **Closing**: `close` is new. `key alt+f4` goes to the foreground window, so if focus moves just before it, it is either refused or risks closing a different window.
- **Machine-readable errors**: `{"ok":false,"error":..,"code":..,"hint":..,"detail":{..}}`. Used for:
  - Binding violations (`WINDOW_NOT_FOREGROUND`). `detail.foreground` returns the window that was actually in front.
  - The lease (`DESKTOP_LEASED`)
  - Window resolution (`WINDOW_NOT_FOUND` / `WINDOW_AMBIGUOUS`)
  - The list and what to do about each: `AGENTS.md` at the repository root
  - Failed operations now also log a summary of their arguments (character counts and the like).
- **Machine-readable state**: `status` gains `serverVersion` (from the csproj version), `logDir` / `shotsDir` and `elevated`.

### v1.3 (2026-11-27) — virtual pen tablet

- Windows Synthetic Pointer API (`CreateSyntheticPointerDevice` / `InjectSyntheticPointerInput`, PT_PEN). No driver, user mode only. The device is created once in the resident process and reused.
- Pressure presets are generic shapes only: `taper` (sin^0.7) / `taper-in` / `taper-out` / `constant`. Pressure can also be given per point, and point values take precedence over the preset.
- Pen and mouse are exclusive: `pen-move` without a preceding `pen-down` is an error, and so is a second `pen-down`. If a sequence fails with the pen down, the pen is force-released automatically.
- Verified (MediBang Paint, pen brush 25 px, 2026-11-27): pressure 512 → line width 13 px, 1024 → 25 px, matching the prototype measurements. The taper peak is reproduced too.
- Caution: calling `pen-down`/`pen-move`/`pen-up` at sparse intervals can make the start of a stroke go missing or thin, because of how the app takes in strokes. For drawing, `pen-stroke` or a `path` with pressure (run in one go inside a sequence) is reliable. Leaving the pen down for a long time can open MediBang's long-press color picker, which moves the foreground window so later input is refused.
- Implementation note: leave `dwTime` in POINTER_TYPE_INFO at 0 (with the real time in it, rapid injection makes `InjectSyntheticPointerInput` return win32 error 87).

### v1.2 (2026-11-26) — from field feedback in a MediBang Paint drawing demo

General fixes for six things that actually got in the way of drawing work. An answer to "the hands are real, but there is no sense of touch or of position".

- **Touch primitives**: `pixel x y` (returns one point's color as numbers, about 5 ms) and
  `histogram [--rect|--window] [--top n]` (a region's main colors and their area ratios). An eyedropper result
  or a flat fill can be verified as numbers, without a screenshot round trip.
- **More verification clauses**: sequence `precond` / `expect` conditions gain `pixel`
  (`[x,y,"#RRGGBB",tol]`) and `regionDominant` (`[x,y,w,h,"#RRGGBB",tol,minFrac]`).
- **Checkpoints**: a `{"do":"checkpoint", ...}` step verifies the state on the spot and,
  on a mismatch, stops the sequence and reports what it observed. `pixelChanged` / `regionChanged` compare against
  a baseline taken when the sequence started (catches "I drew it, but nothing changed").
- **Receipts**: sequence results automatically include crop image paths of the areas touched (path points, clicks, drag ends)
  (`--no-receipt` turns this off).
- **Dry run**: `sequence --dry-run` replays only the cursor path and presses no button or key.
  The shape can be checked before the real run.
- **find-image / find-text**: an eye fallback for apps with a shallow UIA tree.
  `find-image --file template.png` (image template matching, coarse → fine two-stage search),
  `find-text <text> [--lang ja-JP]` (the built-in Windows OCR; needs the language pack).
- **Relative anchors**: `click --anchor <hwnd|title> --rel dx,dy` (negative values count from the right / bottom edge).
  Stays on target when windows or panels move.
- **Pixels everywhere**: raw mouse events accept pixel `x/y` in addition to normalized `dx/dy`,
  and the server converts them. Sequence files can be written entirely in pixels.
- **Focus binding**: `--hwnd <n>` on every command. Input is refused before sending if the target window is not in front.
  In a sequence every step is watched, and the sequence stops if the foreground is taken away.
- **Focus lease**: `lease acquire [--ttl sec] / release / status` (`--owner <name>`,
  or the environment variable `DESKTOP_AGENT_OWNER`). While held, input from other owners is refused.
  Input also takes an automatic 20 s provisional lease, but an explicit acquire can take over a provisional one
  (a fix for a deadlock found in a drill). Prevents desktop conflicts between scheduled jobs and between tasks.

### v1.1 (2026-11-12) — stages 1–2, following a consultation with Fable 5.2

- **Condition waits in sequences**: a step can carry `"precond"` / `"expect"` (a condition object:
  `process` match / `window` partial match / `uiaText` partial match on an element name, `precondTimeoutMs`
  default 3000, `expectTimeoutMs` default 5000), so it waits for an observable state
  instead of a fixed sleep. On failure it reports the foreground state it observed.
- **Response digest**: every desktop-operation response carries `fg` (foreground process name, title, hwnd).
  Fewer round trips to check state.
- **paste**: see the table. The clipboard is per Windows session, so setting it from the SSH side never reaches
  the interactive session (demonstrated on 2026-11-12); this is the permanent fix.
- **Lock re-check**: the lock state is re-read up to 4 times, 400 ms apart, before refusing
  (a transient flicker of the secure desktop had been misreported as "locked" and stopped work).
- **Image-coordinate clicks**: see the table. A model can give coordinates in the downscaled image it is looking at.
- The main cause of round-trip latency was setting up the SSH connection (about 2.2 s each; the server itself takes about 0.15 s),
  so the cloud AI side reuses the connection with ControlMaster (about 0.6 s each).

### Snapshot design (the point is saving tokens)

Learned from a browser-side accessibility snapshot that reached 277 KB:

- Walk the ControlView, then prune bottom-up to "interesting" elements only (those with patterns, focusable ones,
  named content types). Plain unnamed Panes and the like are dropped.
- Records use a short form: `{id, p=parent, t=type, n=name, r=[x,y,w,h], en, off, foc, pat, val, aid}`.
  The legend comes with every response in `legend`.
- **Element ids are stable IDs**: numbered from a path key (control type + AutomationId first, then name),
  so the same element keeps the same id across snapshots of the same window. A click with an old id still works.
  The key of the root (the window) does not depend on the title, since editing changes the title.
  If a container's name changes, the ids below it are renumbered (e.g. renaming a Notepad tab).
- `--diff`: returns what was added (elements), changed (changed) and removed (removed = ids only) since last time.
- `--region`: keeps only the subtrees that intersect a rectangle (useful for looking at just a dialog; measured 118 → 16 elements).
- WinUI PopupHost subtrees (transient noise such as key tips) are pruned.
  Open menus and the like appear as separate top-level windows in `windows`; snapshot those instead.

## Measured latency (2026-11-11, 2560×1440, one monitor, the author's PC)

| Operation | Measured |
|---|---|
| status / ping response | 2–35 ms (single-digit ms after the first JIT) |
| full-screen screenshot, JPG q80 (2560×1440) | capture 56 ms (433 KB) |
| window screenshot, JPG | capture 25 ms |
| half-scale screenshot, JPG | capture 51 ms (including the downscale) |
| snapshot (Notepad, 46 elements) | 263 ms (dominated by walking the UIA tree) |
| click (Invoke) | 3–57 ms |
| type 45 characters | 9 ms |
| hold 400 ms requested | measured 400 ms (error 0) |
| sequence of 4 steps (delay + hold mixed, 1.41 s total) | start-offset error 0.4–9.3 ms (cumulative); hold 500 ms → 501 ms measured, 250 ms → 257 ms |
| resident memory | right after start WS 57.8 MB / private 16.2 MB. After a full smoke run WS about 100 MB / private about 23 MB. Idle CPU is nearly 0% (no polling) |

### The honest bottleneck

Input execution and timing in the server are millisecond-level, as above, so continuous operation on the order of
"a slow driving simulation" (a list of operations built in advance as a sequence) is within the design.
**The real limit is the model's decision cycle** (look at a screenshot → think → decide the next move takes
several to tens of seconds per round trip), so frame-by-frame reflexes are not possible. What works is
the loop "observe → run a few seconds of operations precisely as one sequence → observe again".
A snapshot of a large app can also take hundreds of milliseconds to seconds (263 ms for Notepad).

## Safety

- Communication is 127.0.0.1 only, with token authentication. The token file has a user-only ACL.
- Every action is recorded in `%USERPROFILE%\tools\desktop-agent\logs\agent-YYYYMMDD.log`
  (JSON Lines: time, command, success or failure).
- A tray icon shows that the agent is resident (menu: show status / stop).
- Four ways to stop it in an emergency: (1) "stop" in the tray menu (2) `desktop-agent.exe stop`
  (3) stop the task `AronaDesktopAgent` (4) place a `STOP` file
  (while it exists, every command except ping is refused; the refusal was verified by measurement).
- **While the screen is locked or the UAC secure desktop is showing, every desktop operation is refused**
  (refused if the input desktop name is anything other than "Default"; it never tries to get past it).
  Because it runs as an elevated process, normal UAC dialogs do not appear for it,
  but a switch to the secure desktop is detected and it stops.

## Known limits

- Screenshots capture the composed screen (CopyFromScreen). Hidden parts cannot be captured
  (even with a window specified, other windows on top of it show up). PrintWindow is not used.
- The locked state has not been tested in the field (the owner's PC could not be locked without asking).
  The detection logic (the OpenInputDesktop name) and the refusal path are covered in code,
  and only normal responses in the unlocked state were measured.
- Key input goes to "the element with keyboard focus in the foreground window".
  `focus` only brings the window to the front; if the input box has no focus,
  type / ctrl+a and the like do nothing (demonstrated in Notepad: clicking the element before typing is reliable).
- Bringing a window to the front works around the `SetForegroundWindow` restriction with an Alt key trick. In the rare case
  it fails, the response shows `foregroundNow:false`.
- Element ids are valid only "within the same window and the same session". Restarting the server
  clears the cache. Old ids for a closed window give an error.
- Some games/apps with their own input path, such as DirectInput, may ignore SendInput
  (a general caveat). Specifying a scan code with `raw` sometimes helps.
- Because the exe is a console-subsystem program, a console window may flash right after logon
  (serve hides it right after starting). It does not affect operation.
- The wrapper for on-PC AIs is a pass-through that returns the JSON as is.

## Smoke test results (2026-11-11; Notepad level only, as a benchmark was running at the time)

1. Full-screen screenshot → the Sydney Opera House wallpaper, the desktop icon column and
   the taskbar (7:54 / 2026/11/11) were visible.
2. snapshot (Notepad) → 46 elements (document, menus, toolbar, title bar) obtained
   with stable ids. Confirmed that `--diff` after typing returns only 5 changes and 2 additions.
3. Notepad launch → click the document element → type 45 characters including Japanese →
   window capture confirmed the input (matching even the status bar's "45 characters") →
   the save-confirmation dialog was found with a region snapshot, and "Don't save" was pressed with Invoke to exit.
   Separately, exiting by Invoke on the close button after emptying the document was also confirmed.
4. idle changed with real input (about 1875 s while away → 22 s after use). Lock detection was
   confirmed for the normal unlocked case (as above, not tested while actually locked).
5. sequence + hold timing was backed by the server's own measurement report (table above).
6. The clipboard set/get round trip and refusal with a STOP file were also confirmed.
