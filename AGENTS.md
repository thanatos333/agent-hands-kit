# AGENTS.md — operating guide for AI agents using Agent Hands Kit

Written for any agent (Claude, Gemini, GPT, a local LLM, a future model) that picks up this kit
for the first time. Follow it as a procedure: the same steps should give the same result on any PC.

## 0. If you were asked to install the kit

A user may only say something like "Set yourself up to operate this PC. Apply <this repository>." That means:

1. Get the repository (clone it, or copy a local copy if you have no network) and follow [SETUP.md](SETUP.md) (the one install procedure, written for the installing agent).
   Steps 0–2 (files, Desktop Agent, PowerShell tools) are required. Steps 3–5 only for apps the user actually has; ask if unsure.
2. Batch the commands that need the user's approval, and say so when you are waiting (`WAITING_FOR_APPROVAL <what>`).
3. Finish with `doctor.ps1 -Deep` and show the user its last line. Installation is done only at `DOCTOR_OK`;
   on `DOCTOR_FAILED`, act on its `next:` and run it again.
4. Tell the user in two or three lines what was installed and where (the home folder, the Desktop Agent path, the task name).

## Windows MCP quick routing

If the MCP host exposes `vision`, first call it with `{"op":"guide"}`.
The Python wrapper is shared by both platforms. This extension needs the Windows
1.16.0 server. [Setup and recipes](desktop-agent-macos/mcp/ADAPTIVE.md).
If missing, see SETUP.md for the opt-in profile. Keep the existing CLI available.

| Goal | Use | Next |
|---|---|---|
| Compact MCP | `describe {}` lists names. Use `describe {"name":"snapshot"}` for the schema. | `call {"name":"windows","args":{}}` lists windows. Call vision and adaptive directly. |
| Short navigation | `adaptive {"op":"short","hwnd":12345,"code":"Home panel\|ctrl+f\|Find box"}` | Replace all examples with observed values. Use only real state transitions. |
| Choose a route | `adaptive route` takes 2–4 equivalent, authorized alternatives with identical guards | One action per task. Never resubmit an uncertain outcome. |
| Reuse after restart | `adaptive library`, then library with template ID, then bind with hwnd and fresh values | Inspect preview before explicit replay. purge clears navigation entries. |
| Fast follow | Read the [live watch rules](desktop-agent-macos/mcp/ADAPTIVE.md#guarded-follow) first | Require authorization, armed detector, matched anchor and foreground. Check lanes in vision status. |
| Repeat navigation | `adaptive` run with numeric hwnd and precond/expect on each supported step | inspect skill/chain, then explicitly replay its ID from the same start. Never replay sends, saves, submissions or deletes. |
| Verify with less context | Predictions skip an optional image only after two consistent outcomes. Checks remain mandatory. | On error inspect actual state, never auto-retry. Use list or forget to manage memory. |
| See a change | Named screenshot and step tools return a crop, full view or unchanged | Map with origin + displayed × pixelScale. Request full=true, scale=1 for detail. |
| Read a fixed indicator | `vision {"op":"profile"}` lists local IDs. Use [read](desktop-agent-macos/mcp/ADAPTIVE.md#fixed-region-states) with profile, hwnd, rect. | For training add preview=true and teach the returned ticket only with a verified label. Treat ? as unknown. Always verify before input. |
| Find one or several targets | `vision` scan with a foreground hwnd, screen rect and tight relative target boxes, or configured classId | Up to two workers share a frame. Use workers=1 to compare. Null is not a target. |
| Follow a calibrated colour locally | `vision` shadow with detector ID, then status within 5 s | Check momentHits, fallbacks and GPU timeouts. For real input use the normal calibration, review and armed watch steps below. |
| Compare results | `vision` report | Compare same tasks, successes, p95 and pixels. Raw JSONL includes per-burst timing. |

## 1. First five minutes

1. **Read the manifest, not the folder names.** `ahk-manifest.json` (repository root, or `<home>\tools\` after install)
   lists every tool, its result marker, what it needs and how to verify it.
2. **Ask the agent what it can do for your task**: `desktop-agent capabilities --task "<words>"` (offline, generated
   from the code: the relevant commands, recipes and error codes). `capabilities --code <CODE>` explains any error.
3. **Run the self-check.**
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File <tools>\doctor.ps1
   ```
   It prints one JSON object (`checks[]` with `id`, `status` ok|warn|fail|skip, `detail`, `fix`) and a last line
   `DOCTOR_OK ...` or `DOCTOR_FAILED fail=<n> first=<id> next: <fix>`. Act on `fix`; do not guess.
   Add `-Deep` to also prove the eyes work (a real screenshot is taken and checked).
4. **Always call scripts the same way:** `powershell -NoProfile -ExecutionPolicy Bypass -File <script> ...`.
   Profiles, execution policy and the current directory then cannot change the result.

## 2. Rules that make results reproducible

| Rule | Why |
|---|---|
| **Judge success by the last line** (`<MARKER>_OK` / `<MARKER>_FAILED <reason> [next: ...]`) and the exit code, never by prose above it. | Output above the last line is for humans and changes between versions. |
| **desktop-agent prints JSON.** `ok:true` = done. `ok:false` = nothing more happened than the error says; read `code`, `hint`, `detail` (section 5). | Branch on `code`, not on English text. |
| **Done means the artifact exists and checks out**, not that an agent (you included) said "done". Check the output file, the window state, the pixel. | A transcript that ends in "OK" proved nothing in a real test: the run had stopped 11 hours earlier, waiting for approval. |
| **If you are waiting for a human approval, say so as your last line**: `WAITING_FOR_APPROVAL <what>`. Batch the steps that need approval so you ask once. | A silent wait looks exactly like success from outside. |
| **Keep state in files, not in your context.** Long work goes through `job-start.ps1` (state in `<home>\jobs\<id>`); resume with `job-status.ps1` / `job-tail.ps1`. | Agents die (quota, crash, context limit). The next one must be able to pick up from the files. |
| **Make each step safe to repeat.** Check before you act (does the file exist? is the window already open?), and use sequence `checkpoint` steps for GUI work. | Re-running after a crash must not double the work or break it. |
| **Tools never write to a drive root.** Home = the folder above the tool's folder; `AGENT_HOME` only overrides it. If you see `C:\fetched`, `C:\state` etc., report it (doctor lists them). | Older versions fell back to `C:\` when `AGENT_HOME` was unset. |

## 3. Driving a GUI app (desktop-agent)

The reliable loop is **find → focus → act → wait → verify**:

```text
desktop-agent windows --process notepad              # find: pick the numeric hwnd (titles are ambiguous)
desktop-agent lease acquire --ttl 300 --owner me     # optional: keep other agents off the desktop
desktop-agent focus <hwnd> --strict --owner me       # focus: error FOCUS_FAILED if it did not come to the front
desktop-agent type "hello" --hwnd <hwnd> --owner me  # act: --hwnd refuses the input if <hwnd> is not in front
desktop-agent wait-for --window-exists "Save As"     # wait: until the effect you expect is there (v1.5)
desktop-agent look --window <hwnd>                   # verify: as text first; an image only if text cannot tell
```

### 3a. Observe cheaply: text first, images only on failure (v1.5)

An image costs tokens by its **pixel count** (roughly width × height ÷ 750 for Claude; JPG quality does not matter),
and every image stays in your context for the rest of the session. Round trips cost seconds each. So:

**Check in this order, and stop at the first that answers the question:**

| # | Check | Use for | Cost |
|---|---|---|---|
| 1 | Put the check **inside the action**: a `sequence` step with `expect` / `settle`, or a `checkpoint` step | Anything you can state in advance ("the dialog opens", "the text appears", "the pixel turns green") | 0 extra calls, 0 images |
| 2 | `wait-for <condition>` | Waiting for an effect: a window opens/closes, a text appears, a pixel changes | 1 call, text only |
| 3 | `pixel` / `histogram` | Colors: a fill landed, a canvas is not black | text only |
| 4 | `look` (`--ocr` for custom-drawn UIs) | "What is on the screen now?": front window, other windows, focus, named controls, OCR lines | text only |
| 5 | `find-text` / `snapshot --diff` | Where is X? What changed in the control tree? | text only |
| 6 | `screenshot --changed` | You need to *see* the effect: returns only the box that changed, or no image at all | small image |
| 7 | `screenshot --rect ... --scale 0.5` | A region you have to judge visually | medium image |
| 8 | Full-screen `screenshot` | Last resort: you are lost | large image |

`screenshot --backend dxgi-guarded` is an opt-in experiment (GDI is the default and the
reference): it returns the GPU frame only when it is a new frame and matches an independent GDI
read; `captureInfo.route` says which one you got. Do not switch it on by default: the DXGI route
is not yet verified on this PC.

Rules:

- **Do not take a screenshot "to confirm" a step that has an `expect`.** If the expectation held, the step did what you asked.
- **On failure the tool already took the picture for you:** a failed `sequence` / `wait-for` returns `code`, `observed`
  (text) and `failShot` (a small JPG of where the check looked). Read `observed` first; open `failShot` only if that is not enough.
- **Batch.** One `sequence` with expectations beats five calls with a look after each. Use `--quiet` when you only need "it worked".
- Use `--compact` (or `DESKTOP_AGENT_COMPACT=1`): one-line JSON with Japanese printed as is instead of `\uXXXX` (read stdout
  as UTF-8). Without it the output is unchanged from v1.4 (indented, escaped), so older scripts keep working.
- In long sessions, keep screenshots as files and open only the ones you need; do not re-open an image to re-check it.

Example: type, press a button, and verify the dialog and the status text, in **one call, no image**:

```json
[
 {"do":"click","x":378,"y":260},
 {"do":"type","text":"hello","expect":{"text":"hello","textRect":[220,245,320,32]}},
 {"do":"click","element":"e3","settle":300,
  "expect":{"windowExists":"Confirm","text":"Saved","textRect":[440,300,270,70]},"expectTimeoutMs":4000},
 {"do":"checkpoint","pixel":[328,361,"#28B45A",30]}
]
```

Condition keys (for `expect`, `precond`, `checkpoint` and `wait-for --cond`; all given keys must hold):
`process`, `window` (front title contains), `windowExists`, `windowGone`, `uiaText`, `text` (+ `textRect`, `textLang`: OCR),
`pixel` `[x,y,"#RRGGBB",tol]`, `regionDominant` `[x,y,w,h,"#RRGGBB",tol,minFrac]`, `not` (a nested condition that must not hold);
in `checkpoint` also `pixelChanged` / `regionChanged` against the sequence start.

- **Always pass `--hwnd <target>` on input** and the same `--owner <name>` on every call. Input to the wrong window is
  then impossible: it is refused before anything is sent (`WINDOW_NOT_FOREGROUND`), and you just focus and retry.
- **Text entry:** `paste --fallback type <text>` is the robust default. It pastes through the clipboard when the readback
  proves the clipboard holds your text, and types the same text otherwise. `type <text>` never touches the clipboard
  (slower for long text). Note that `paste` leaves your text on the clipboard: the user's previous clipboard content is gone.
- **Closing a window:** `close <hwnd> [--expect-process name]`. It sends the window's own close request (like the title-bar X),
  needs no focus, and cannot hit another window. Do **not** use `key alt+f4`: it goes to whatever is in front.
  If the app asks "save changes?", `close` returns `CLOSE_BLOCKED` with the dialog in `detail.dialogs`;
  decide that dialog explicitly (never discard the user's work without their say), then `close` again.
- **Coordinates are physical pixels** of the virtual screen (`monitors` shows layout and scaling). A screenshot taken with
  `--scale 0.5` has half the coordinates; use `click --ixy x,y --img WxH` to click in image coordinates.
- **Long GUI work:** put the steps in a `sequence` file with `checkpoint` steps; try it once with `--dry-run`.
- **Logs and receipts:** every action is a JSON line in `logs\agent-YYYYMMDD.log`; screenshots and sequence receipt crops go to
  `shots\` (paths: `desktop-agent version` or `status`). A supervisor can follow your progress from there.

### 3b. Reacting faster than you think: reflexes (v1.6, guided in v1.7)

Your own round trip (observe → decide → act) takes seconds. When the app needs a reaction within a fraction of a second
(a prompt that is on screen only while a character passes a door, a timing window in a game, a button enabled briefly),
do not try to observe faster. Arm a **reflex** in the server instead, and keep thinking. Full pattern:
[`patterns/reflex-watch.md`](patterns/reflex-watch.md).

You do not need to remember the steps: **every detector response carries `state` and a literal `next` command.**
Start with `desktop-agent capabilities --task "<what you want to react to>"`; it returns the recipe and commands.

1. **Find the window and its client area**: `windows --process <name>` (see `client`), `screenshot --client <process>`
   while the thing is visible. Use `--anchor <process>` on detectors: rects are then client-relative and follow the window.
2. **Define the detector with its meaning**: `detector suggest --from <that png> --point x,y --anchor <process>` proposes
   rect, template and key color; then `detector add <id> --recipe text-prompt --anchor <process> --rect ... --template ...
   --key-color ... --meaning "the [E] Enter prompt is on screen" --not-meaning "that pressing E now will work"`.
   Write the meaning as what you can see, and the not-meaning as what you might wrongly conclude from it.
3. **Samples on the live path**: `detector sample <id> pos` while it is visible, `detector sample <id> neg` while it is
   not **and** while every look-alike is visible (3+ each). Many frames: `detector record` + `detector label`.
4. **Calibrate**: `detector calibrate <id>`. `fire:false` means the samples overlap: fix the detector, never lower the
   margin to force it. Read `warnings` (no hard negatives, weak margin).
5. **Shadow trial, then review**: `watch '[{"det":"<id>","shadow":true}]' --add`, do the real task, then
   `detector review <id>`: look at each fire's frame and mark it `real` or `false`. No false fire → `armed`.
6. **Act in chunks, with an expected outcome**: `plan '["w:800"]'` for your next 1–2 s of input, and
   `watch '[{"det":"<id>","then":["e:80"],"settleMs":250,"requireHwnd":<hwnd>,"expect":{"det":"<success detector>","withinMs":2000}}]'`.
   The watch releases what the plan holds, waits 250 ms (the target stops), then presses.
7. **Read what happened**: `events --since <next>`: `fire`, then `outcome` `confirmed` or `unconfirmed`; `watch-expired`
   if it never fired (with the best score it saw). Success is the app's own state (a second detector, a log), never
   your assumption. If fires do not succeed, open the saved frames before changing anything.

### 3c. The full toolbox: every feature, and when to use it

The sections above teach the basic flow and the reflex flow. This section is the complete map, so a
feature you do not know about is never the reason a task went slowly. Two meta-rules first:

- **You can always ask the kit itself.** `capabilities` lists every command with usage and gates;
  `capabilities --task "<words>"` narrows it to a task, `--command <name>` gives one command,
  `--code <CODE>` explains an error. Every error and detector response carries a literal `next`
  command. Follow it before improvising.
- **Spend turns on decisions, not on watching.** Batch with `step`/`sequence`, read state as
  deltas, delegate continuous work (watch, follow, program) to the server. The anti-patterns are
  at the end of this section.

#### Observing (cheap first, pixels last)

- `status` / `idle`: server version, elevation, lock state; seconds since the user's last input
  (is a human on this PC right now?).
- `monitors`: layout, DPI, scaling. Coordinates are physical pixels of the virtual screen; never
  carry coordinates from another PC.
- `windows [--process p] [--title t]`: hwnd, window rect and client rect per window. Open menus
  appear as separate top-level windows.
- `look`: one text-first call — front window, other windows, the focused element, named controls
  with the ids `click` accepts, and with `--ocr` the OCR lines with positions. When UIA sees no
  named control (custom-drawn UIs, painting apps, games), it says so: switch to pixels.
- `snapshot`: the UIA tree with clickable element ids. `--diff` compares with the previous call;
  a `--delta SESSION` returns only what changed since `--since REV` (a real app tree went from
  16,731 to 1,047 bytes, about 94% less), and `--wait-change MS` waits for the next change instead
  of polling. `--baseline SESSION` resets. Prefer element ids over coordinates whenever they exist.
  **To find one control, do not read the whole tree: `snapshot <window> --query "save as"`
  (and/or `--role Button`) returns only the matching elements with clickable ids** (Chrome:
  12,291 → 1,016 bytes). **To poll a window that is probably static, add `--skip-unchanged`**:
  an unchanged screen answers `{unchanged:true, hash}` (~80 bytes) and the ids you already
  hold stay valid; with several pollers pass `--if-hash` instead.
  **With `--delta`, add `--changes`** to get one operation list (add with `new:true` =
  [NEW], set with only the changed fields, del) instead of full rows; `--mirror` reads
  the server's copy of the session tree back without a UIA walk if you lost yours.
- `links [window] [--max n] [--contains text]`: every hyperlink in the window with its URL and an
  element id (`l1`, `l2`, ...), in one call. The server walks as deep as the links sit (page links
  live at depth 12-14, below snapshot's default depth of 10), so there is nothing to tune. This is
  the standard way to open an item in a list of links — see Pointing and clicking.
- `verify --file checks.json [--window w] [--detail L0|L1|L2|L3] [--timeout ms]`: semantic checks
  judged on the server in one call, instead of reading a whole snapshot back. **Confirm a landing
  with `verify`: a `document-name` check plus the target id in a `document-url` (`pathId`) check.**
  **After filling a form, confirm with `verify`: one `element-value` check per field.** Kinds:
  element-value, element-state, document-name, document-url, link-target, related-elements
  (author and body inside the *same* container), count, appeared-since (baseline = an earlier
  verify response's `evidenceId`), persisted (optionally Invokes a reload element first),
  file-result, no-error. Verdicts are three-valued — pass / fail / **unknown**: a verdict that
  rests on absence is only definite when the scan was complete and nothing was loading, so
  unknown means "not proven", never success. L0 returns just the verdicts and the evidenceId;
  a non-pass verdict automatically includes L1 details (reason/expected/actual), and
  `--detail L2`/`L3` adds matched-element context / tree when you need to see why.
- `links --refs`: every kept link is also stored server-side under a durable ref (`r1`, `r2`, ...)
  and the reply omits the URLs. **When you will act on list items later, use refs, not transcribed
  URLs or ids**: open one with `open-ref <ref>` (re-resolved by URL in the same window — it survives
  re-renders and later links/snapshot calls), and confirm the landing with `verify` using the same
  ref (`document-url` / `link-target` checks accept `"ref"`). A vanished or ambiguous target fails
  with a `REF_*` error and clicks nothing — re-run `links --refs` instead of guessing. Store long
  values you must reuse (draft bodies, URLs, file paths) with `ref-put` and enter them with
  `paste --ref`; `ref-list` shows names/labels only, `ref-get` reads a payload back.
- `journal`: the server records every operation and its result (ok / pass / fail / unknown /
  error) itself, across restarts. **Give send-like operations an `operationId`**: a resend with
  the same id is refused (`DUPLICATE_OPERATION`) once the journal shows it may have taken
  effect. Before resuming interrupted work, read `journal` to see what already ran instead of
  re-deriving it from the screen. Entries also carry the server-measured `elapsedMs`, a
  derived `phase` (`pre` = nothing ran, `maybe-sent` = input may have been sent and the
  outcome is unconfirmed, `confirmed` = the outcome is known), and, for verify and
  transaction, a server-generated `reason`. Any call may carry
  `"ctx": {proc, step, trial, env, applied, terminal}` labels (procedure version, step id,
  trial id, environment class, constants in force, last-entry marker); they are recorded
  as-is and never carry payloads. `journal --recovery` reads the labelled entries back as
  recovery episodes: each failed step of a trial is classified by what the journal itself
  shows made it recover - `time-only` (the retry simply came true later),
  `research-same-target` (a fresh observation intervened and the success hit the same
  target), `env-change` (the environment class changed first), `unresolved` (no success
  recorded; `closed` when the trial left a terminal entry), or `unclassified`
  (interventions overlap, or the re-search landed elsewhere). Failures without ctx cannot
  form episodes and are counted as `contextlessFailures`, never silently dropped. Use the
  classification to see where a procedure actually loses time and what fixes it; it is an
  analysis of the record, not a resend permission - the duplicate guard above still
  decides that.
- `transaction --file txn.json`: run ONE effectful operation (send / save / submit /
  approve) as a verified contract in a single call, instead of operating first and
  confirming in separate calls. The file holds `{operationId, window?, targetRef?,
  preconditions?, preTimeoutMs?, operation, postconditions?, postTimeoutMs?, receipt?}`;
  `operation` is any single action body (click / paste / step / open-ref / setvalue ...).
  Preconditions (verify checks) are judged first: on fail the call returns
  `TXN_PRECONDITION_FAILED`, on unknown `TXN_PRECONDITION_UNKNOWN` — in both cases
  **nothing ran**, the attempt is journaled as not-executed, and you may fix the cause
  and resend with the SAME operationId. Once the preconditions pass, a write-ahead
  journal marker is written and the operation executes exactly once; postconditions
  then arbitrate the outcome as `confirmed`, `postcondition-failed`, or
  `outcome-unknown`. Executed outcomes always carry `retryAllowed: false` and are never
  retried automatically: for `outcome-unknown`, read `journal` and the real state and
  decide yourself — resending the same operationId is refused (`DUPLICATE_OPERATION`).
  Nested transactions and meta/async actions (journal, goal-run, program, ...) cannot
  be the operation. The server handles calls serially, so a long postcondition wait
  (postTimeoutMs, max 10000) queues other calls behind it.
- `pixel x y` / `histogram`: one point's color as numbers (about 5 ms), or a region's dominant
  colors and area ratios. Verify an eyedropper result, a fill, a status lamp — without an image.
- `find-image --file t.png [--scales ...]`: template matching for elements UIA cannot see.
  One-off searches only; for repeated fast checks build a detector instead.
- `find-text <text> [--lang ja-JP]`: built-in OCR. Small regions are enlarged automatically.
- `screenshot`: pixels, scoped by `--window`, `--client <process>`, `--rect` or `--element`.
  `--format jpg --scale 0.5` keeps it cheap; `--inline` returns Base64 in the response;
  `--changed` returns only the box that changed since your last `--changed` shot of that scope
  (no change, no image). Capture the client area (`--client`) when you will use its pixels as
  detector/anchor coordinates.

#### Pointing and clicking

- `click`: by element id (uses the Invoke/Toggle pattern first), by `--xy x,y`, by
  `--anchor <window> --rel dx,dy` (relative to the window; negative counts from the right/bottom
  edge — stays on target when panels move), or by `--ixy x,y --img WxH` (coordinates read off a
  downscaled screenshot; the server converts). `--button` and `--count` cover right/middle and
  double clicks.
- **Opening an item in a list of links: `links`, then `click <id>` — not coordinates.** The click
  runs the element itself (Invoke), so a dense list whose rows keep shifting (a live forum index)
  cannot make it miss the way a coordinate click does. Measured on a real forum listing
  (old.reddit, 10 targets): coordinate clicks landed 4/10 at a 27 s median; the links route
  landed 10/10 at a 3.6 s median. Verify the landing with `snapshot`: the new page must carry the
  item's own id (its comments URL) and its Document name must be the item's title (a trailing
  " : <community>" is part of the page title) — an id alone can also appear inside other items'
  pages. If `links` finds nothing, the surface is not UIA-backed (custom-drawn UI): fall back to
  pixels.
- `move x y` / `move dx dy --rel`: absolute, or a raw relative delta (game camera look, works
  with a hidden cursor). `--steps n --interval-ms ms` splits a relative move into n parts for
  smooth, even turns; games damp large single moves, so split at about 300 counts and verify the
  heading afterwards — sensitivity is not constant.
- `drag x1 y1 x2 y2 [ms]`, `scroll dx dy [x y]`, `path` (a timed interpolated move through `points` — each `x,y` or `x,y,pressure` — over `duration` ms; with pressure it draws as a pen stroke): in a
  `step`, scroll needs its `x`/`y` or it is silently ignored.
- `mouse-stream dx dy [--button left|right|middle] [--step n] [--interval-ms ms]`: for apps that
  read the mouse's movement itself (raw input / DirectInput — an orbit camera dragged with a held
  button, Cold Waters' external camera). It holds the button, streams deltas of at most `--step`
  counts, then releases, in one action. Coordinate moves, relative moves and drags do nothing in
  such apps. **Apps come in these two types — cursor-position and raw-delta. Run a small test to
  learn which type the app is before driving it.**
- `raw '<json events>'`: single SendInput events (any VK/scan code, any MOUSEEVENTF bit, pixel
  `x`/`y` accepted). The escape hatch: hold a mouse button for a charged attack
  (LEFTDOWN, wait, LEFTUP), send a key the chord syntax cannot name, and similar.

#### Keys and text

- `key <chord>`: `ctrl+s`, `alt+f4`, also `vk:0x73` and `scan:0x3B`. In a step the form is
  `{"do":"key","chord":"ctrl+l"}`.
- `keydown` / `keyup` / `hold <key> <ms>`: separate press and release, or an exact timed hold.
  In a step, a hold is a `keydown` whose `keyup` carries the `delay`; there is no `wait` action —
  waiting is always the next step's `delay`.
- `type <text>`: Unicode typing (surrogate pairs supported). Never touches the clipboard, slower
  for long text.
- `paste <text>` / `paste --file f`: the robust default for text entry — set the clipboard, read
  it back and verify, then Ctrl+V, all inside the server. `--verify strict|lenient`,
  `--fallback type` types the text instead when the clipboard cannot be trusted. It refuses,
  with a reason code, when the clipboard was overwritten by someone else; it never pastes the
  wrong text. Note it leaves your text on the clipboard.
- `setvalue <id> <text>` / `scrollintoview <id>`: write a field's value directly through UIA —
  the most reliable entry of all when the element exists.
- `clipboard get|set`: read or write the clipboard itself (same-session only; another session's
  clipboard does not reach the user's apps).
- `suggest-key "phrase"`: offline shortcut suggestions (Japanese or English) without sending
  input.

#### The pen (drawing)

A virtual pen tablet (Windows Synthetic Pointer, PT_PEN; no driver). Pressure is 0–1024 and
actually reaches painting apps: in MediBang Paint a 25 px pen brush drew 13 px at pressure 512
and 25 px at 1024.

- Step actions: `pen-down`, `pen-move`, `pen-up` (pen and mouse are exclusive; a second
  `pen-down` is an error; a failed sequence force-releases the pen).
- `pen-stroke` and `path`: draw a whole stroke in one go inside a sequence — the reliable way.
  Sparse separate pen calls can lose or thin the start of a stroke, and leaving the pen down can
  open a long-press color picker that steals the foreground.
- Pressure per point, or a preset shape: `taper` (sin^0.7), `taper-in`, `taper-out`, `constant`.
  Point values win over the preset.

#### Bundling and flow control

- `sequence`: timed steps inside the server. Each step may carry `delay`, `settle` (wait until
  still, instead of a fixed wait), `precond` / `expect` (condition objects: `process`, `window`,
  `uiaText`, `pixel`, `regionDominant`, `pixelChanged`, `regionChanged` against the sequence
  start, `windowExists`, `windowGone`, `text` (OCR), `not`), and `checkpoint` steps that verify
  on the spot. A failed check stops the sequence and the request itself fails with that `code`
  (the envelope is `ok:false`, never a quiet `ok:true`); the full report — per-step results, a
  small `failShot` of the checked area, and for a precond/expect timeout a `failedCondition`
  trace naming the condition — rides in the error `detail`. `--dry-run` replays only the cursor path and presses nothing; `--quiet`
  shrinks a success answer to `{ok,executed,totalMs}`; receipts (crops of the areas touched) are
  included unless `--no-receipt`.
- `choose` (a step): runs the first matching branch once (1–16 cases) — "if the dialog says
  Saved, do nothing; if it is still a draft, press Ctrl+S". Test with `--dry-run`.
- `step`: sequence → settle → capture in ONE request, returning an inline JPEG — the low-latency
  loop for remote and game control. Games never hold still: give a fixed settle `{"ms":n}` or a
  stillness rect on a static HUD part, or the default settle burns a second timing out (a timeout
  is not an error; the shot is taken anyway).
- `plan '<json steps>'`: asynchronous timed keys (`["w:300", {"key":"b","ms":80,"at":400}]`);
  returns at once. A newer plan, or a firing watch with `then`/`releaseHeld`, supersedes it;
  held keys are always released. `plan --cancel` stops it.
- `guarded-plan ... --hwnd n`: timed keys with pointer-takeover detection and continued guard
  checks.
- `wait-stable` / `wait-for`: wait until a region stops changing, or until a condition holds
  (`--window-exists`, `--window-gone`, `--fg-title`, `--process`, `--uia-text`, `--text`,
  `--pixel`, `--cond`, `--any` for the first of several outcomes). Always prefer these over
  fixed sleeps. With `--wait-policy signal` (SPEC-3, feature `wait.signal.v1`) the wait also
  wakes on WinEvent/UIA notifications instead of relying on the 150 ms poll alone (the poll
  stays as the fallback); the answer's `waitStats` says which source fired and how long the
  detection took. The same policy works per-step as `waitPolicy` on a sequence/step
  `precond`/`expect`.
- `goal run --file f.json` (SPEC-1, feature `goal.once.v1`): ONE request that registers the
  trigger/success detectors, waits for the trigger, sends the recipe's single key exactly
  once, confirms on a different detector and cleans up — no observe/re-judge round trips in
  between. v1 ships one recipe, `gym-enter-v1` (reflex-gym Enter). The reservation is
  exclusive: other input is refused (`GOAL_BUSY`) while a run is active, and a disconnect
  does not cancel the run — `goal status --id <runId>` re-attaches and returns the saved
  result within the deadline, `goal cancel --id <runId>` aborts it. `status` shows
  `data.instanceId`; run results live for one boot only.

#### Reflexes: detectors, watches, follow, programs

- **Detectors** are named screen tests (`template` with optional `--key-color` and a subtracted
  `--lookalike`, or `color` fraction). Lifecycle: `detector add` (with `--meaning` — what you
  see — and `--not-meaning` — what it does not prove; the costliest errors are wrong meanings)
  → `detector sample pos|neg` (through the live path; include every look-alike among the
  negatives, 3+ each; file samples carry `--file png --origin x,y`) → `detector calibrate`
  (fire rights only when every positive beats every negative by the margin) → shadow trial →
  `detector review` (mark fires real/false; no false fire and 2+ real → armed). Helpers:
  `detector suggest` (propose rect/template/key color from one positive frame), `record` +
  `label` (collect frames during real work and label the hardest first), `probe` (scores now),
  `show`/`status`/`list` (state and the literal next command), `verify` (re-check a stale
  detector), `arm --force --reason` (a human's recorded decision), `export`/`import` (move a
  detector to another PC; fire rights never travel), `report` (an HTML page of the registry). `recordings` lists what `record` collected;
  `remove` forgets a detector (its folder stays on disk).
  Recipes (`capabilities` lists them): `dialog-appeared`, `hud-indicator`, `region-changed`,
  `text-prompt`.
- **Anchors**: `--anchor <process>` makes a rect client-relative; the watcher follows the window
  and idles while it is closed or minimized. A calibration stores an environment fingerprint
  (monitors, DPI, client size, app version); a change makes the detector `stale` until verified.
- `watch '<json array>'`: server-side reflexes checked every ~15 ms (faster with the DXGI path),
  independent of your turns. Fields: `det`, `shadow` (never sends input), `then` (keys to press),
  `settleMs` (release held keys, wait for the target to stop, then press — this ordering is the
  difference between boarding 8/23 and 8/10 in the prototype), `requireHwnd`, `expect`
  (a success detector and `withinMs`; every fire gets an `outcome` event, confirmed or
  unconfirmed), `edge` (fire once per appearance). Registering a watch as non-shadow is the
  switch that lets it send real input.
- `follow`: put it on a watch to track a moving target with prediction (median error about 1 px
  in the kit's measurements) and, on a non-shadow watch, correct the real cursor
  (`input: {gain, maxCounts}`). Read the current centroid and prediction from
  `watch-status.tracks`. Do not steer a follow target by hand from screenshots.
- `program --file graph.json`: a bounded local state machine with guarded inputs and timeout
  recovery — a fixed procedure that runs server-side without your turns. `--dry-run` first.
- `events [--since n] [--wait-ms n]`: what fired, was blocked, or expired (`watch-expired`
  carries the best score seen; `plan-superseded` tells you a plan was replaced). `watch-status`:
  armed watches, tick cost, last scores, held keys. `release-all [--clear-watches]`: let go of
  everything, now.

#### Windows, apps, and the desktop itself

- `focus <hwnd|title> --strict`: bring to front or fail loudly (`FOCUS_FAILED`); sends nothing
  when the window is already in front. Pass `--hwnd <target>` on input: it is refused before
  sending (`WINDOW_NOT_FOREGROUND`) instead of landing in the wrong window.
- `close <hwnd|title>`: the window's own close request — no keystrokes, no focus needed, cannot
  hit another window. Never use `key alt+f4` for this. An unsaved-changes dialog comes back as
  `CLOSE_BLOCKED` with the dialog in `detail.dialogs`; decide it explicitly, never discard the
  user's work unasked.
- `launch <app> [--args ...]`: start a program in the interactive session.
- `lease acquire [--ttl s] | release | status`: hold the desktop exclusively (`--owner <name>`).
  Input takes an automatic 20 s provisional lease; while another owner holds the lease, input is
  refused with `DESKTOP_LEASED` — wait for it, never fight it.
- The four gates (from `capabilities`): the lease, the `--hwnd` foreground binding, elevation
  (a non-elevated server cannot send input to elevated windows), and the STOP file (refuses
  everything but `status`; a human put it there — never remove it). A locked desktop or a secure
  desktop (UAC) refuses all input until a human unlocks; do not retry in a loop.
- `stop-server`: stop the resident server. `version`: client version and paths, works offline.
  A second, isolated server for testing: `DESKTOP_AGENT_PORT` / `DESKTOP_AGENT_DIR`.
  `--compact` (or `DESKTOP_AGENT_COMPACT=1`) makes output one line with raw UTF-8, for token
  economy. Every action is logged as a JSON line in `logs\agent-YYYYMMDD.log`; screenshots and
  receipt crops land in `shots\` — a supervisor can follow your progress there.

#### Beyond the GUI (the rest of the kit)

- **App wrappers** (`components/app-wrappers`): run the real app headlessly and judge success by
  declared outputs, not exit codes — `blender-run.ps1` (Blender Python), `inkscape-run.ps1`
  (Inkscape CLI), `gimp-run.ps1` (Script-Fu/Python-Fu), `freecad-run.ps1` (FreeCAD Python),
  `kicad-run.ps1` (kicad-cli: DRC/ERC, exports), `ltspice-run.ps1` (batch simulation), and
  `img-peek.ps1` (small previews/contact sheets so you can check an image without loading the
  full file). **Prefer a wrapper over GUI clicking whenever the task is scriptable**; drive the
  GUI when the task is inherently visual or interactive.
- **PowerShell tools** (`components/powershell-tools`): `everything-search.ps1` (instant file
  search), `read-doc.ps1`, `web-read.ps1`, `job-start.ps1` / `job-status.ps1` / `job-tail.ps1`
  (background jobs), `run-scheduled.ps1` / `schedule-self.ps1`, `doctor.ps1`, `cap-output.ps1`,
  `delegate.ps1`, `tool-help.ps1`, `strata-lock.ps1`.
- **MCP surfaces**: the stdio wrapper (`desktop-agent-macos/mcp/ahk_mcp.py`, cross-platform) exposes named tools plus a general `request` tool that passes any action through as JSON — every action in this section, `goal` included, is reachable through it. `components/desktop-mcp` (the kit's own MCP server) is deliberately narrower: a small observe-first tool set (`observe`, `click`, `type_text`, `press_key`, `scroll`, `focus_window`, `open_app`, `wait_for`, `screenshot`, `snapshot_delta`, `watch_events`) with its own safety gates, not a full passthrough. The Copilot Studio bridges live in `components/copilot-studio`. The HTTP API on 127.0.0.1:8791 takes the same action vocabulary as JSON.
- `components/reflex-gym`: a practice app for detectors, watches and follow — rehearse there
  before a real game. `components/notification-watcher` and `components/voicevox-harness` cover
  notification monitoring and VOICEVOX operation.
- **macOS**: the Mac agent speaks the same protocol and action vocabulary on the same port.
  Known difference: it refuses snapshot delta parameters with an explicit
  `NOT_SUPPORTED_ON_MACOS` error instead of silently ignoring them. Screen Recording and
  Accessibility permissions gate it, like any Mac automation.

#### Anti-patterns

- Polling screenshots to detect change (that is `watch`, `wait-for`, `--changed`,
  `--wait-change`).
- One round trip per click (that is `step` / `sequence`).
- Steering a moving target by hand every turn (that is `follow`).
- Fixed sleeps (that is `wait-stable` / `wait-for` / a step's `settle`).
- Estimating coordinates from a downscaled screenshot for a consequential click (use snapshot
  element ids, `--ixy`, or visual grounding).
- Declaring success from the same screen you acted on, without a fresh look — or from a
  same-session redisplay of a settings page. A result counts when a fresh observation, ideally
  through a different path, shows it.

#### Standard procedures (measured, not guessed)

These defaults come from timed A/B trials against the previous habits (the PRACTICAL trials,
2026-12-19; trial records `trial-results.md` and `round2-results.md`). Each cleared the
adoption line — at least 15% less time per successful task and zero misoperations — unless
noted.

- **Locate after opening.** When a list or menu opens, re-locate the target row from a fresh
  snapshot, click the element, and confirm with `expect`. Never click a list row from
  coordinates measured before the list opened: rows shift as the list settles, and the blind
  click picked the neighbouring row in 10 of 20 trials. Locating after opening went 20/20
  with no misoperations and was 65% faster per success (recovery included).
- **Wait on signals; prove success with the smallest sufficient evidence.** Prefer
  `waitPolicy: signal` over polling, and do not append a fixed `settle` after the last input
  — it runs in full even when the effect already landed. Confirm success with a snapshot when
  only state matters and an image only when pixels matter: in the trials, none of the old
  habit's confirmation images were ever used for a judgement, while signal waits plus minimal
  evidence cut task time by 24-52%. Read a condition's outcome from its receipt or from
  independent evidence, never from the sequence's `ok` flag alone.
- **Route rule-shaped work to a direct means.** When the rule is fully decidable (sort files
  by extension, rename by pattern), run one verified script instead of driving the GUI item
  by item (83% faster in the trial, same zero misoperations). Keep the GUI for targets that
  need visual judgement; the routing reverses when the rule is ambiguous.
- **Edit forms by difference only.** Read the current state once, write only the fields that
  differ (parents before children; re-read after a parent changes), then verify with one
  snapshot. Rewriting every field — including ones already correct — moved linked child
  fields and caused the trial's misoperations; the diff-only habit was 72% faster with none.
  Clearing a field means select-all + Delete; pasting an empty string is a no-op.
- **Record, confirm, resume — never resend blind.** For multi-item sends or saves: record
  each item's start before sending, confirm its appearance in the real destination, and on
  resume send only the unconfirmed remainder. On interruption the resend-everything habit
  duplicated 21 sends and failed 9 of 9 trials; the recorded habit finished 9 of 9 with zero
  duplicates. The record costs time on an uninterrupted run, so weigh it against the
  interruption risk.
- **Check for an existing window before launching.** Look the window up first and identify
  it by hwnd or an existence check, not by title: with two same-titled windows, title-based
  focus failed as ambiguous in 5 of 5 trials and the sends landed in the wrong window.

## 4. Environment facts to check, not assume

| Fact | How to see it | What it changes |
|---|---|---|
| Interactive session vs session 0 (SSH, service) | doctor `session` | GUI calls must go through the resident server; it already runs in the user's session. |
| Desktop locked / UAC prompt | `status` → `locked`, `inputDesktop` | All input is refused until a human unlocks. Do not retry in a loop. |
| Server elevated (admin) | `status` → `elevated` | A non-elevated server cannot send input to elevated windows. |
| Version of the running server | `status` → `serverVersion`; doctor compares it with the exe on disk | After an update the server must be restarted. |
| Screen layout / DPI | `monitors` | Never hard-code coordinates from another PC; find them by `snapshot`, `find-image`, `find-text`. |
| UI language | `snapshot` / `find-text --lang` | Button names differ (`保存` / `Save`); prefer UIA element IDs or `--lang` to match. |
| STOP file | doctor `desktop-agent:stopfile` | A human stopped the agent on purpose. Never remove it yourself. |

## 5. Error codes (desktop-agent)

Generated from the code (`desktop-agent capabilities --code <CODE>` gives one entry). Every coded error also carries
`next`, a command to run, in the response itself.

<!-- generated:errors -->
| `code` | Meaning | Next | Since |
|---|---|---|---|
| `WINDOW_NOT_FOREGROUND` | `--hwnd` target was not in front; nothing was sent. `detail.foreground` says what was. | focus <hwnd> --strict, then retry the same command (to close a window: close <hwnd>) | 1.4 |
| `FOCUS_FAILED` | `focus --strict` could not bring the window to the front. | screenshot to see why (dialog? UAC? another app holding focus?); send no input meanwhile | 1.4 |
| `WINDOW_NOT_FOUND` | The window selector matched no window. | windows --process <name>, then use the numeric hwnd | 1.4 |
| `WINDOW_AMBIGUOUS` | The window selector matched several windows. | windows --title <text>, then use the numeric hwnd | 1.4 |
| `WINDOW_MISMATCH` | `close --expect-process/--expect-title` did not match; nothing closed. | windows (the hwnd may have been reused), then close the right one | 1.4 |
| `CLOSE_BLOCKED` | The window is still open after the timeout; `detail.dialogs` lists the app's open dialogs. | decide the dialog explicitly (never discard the user's work unasked), then close again | 1.4 |
| `CLOSE_FAILED` | The close request could not be delivered (an elevated window refuses a non-elevated sender). | status (elevated?); ask the user | 1.4 |
| `DESKTOP_LEASED` | Another owner holds the desktop lease (`detail.holder`, `secondsLeft`). | lease status; wait and retry, or use the same --owner on all your calls | 1.4 |
| `PASTE_READBACK_UNREADABLE` | The clipboard could not be read back (another program kept it open). Nothing was pressed. | paste --fallback type <text> | 1.4 |
| `PASTE_CLIPBOARD_OVERWRITTEN` | Another program replaced the clipboard after the write. Nothing was pressed. | paste --fallback type <text> | 1.4 |
| `PASTE_READBACK_MISMATCH` | The readback differs from the text. Nothing was pressed. | paste --fallback type <text> | 1.4 |
| `PASTE_CLIPBOARD_BUSY` | The clipboard could not be written, or stayed locked so a Ctrl+V would be ignored. | retry once, then paste --fallback type <text> | 1.4 |
| `WAIT_TIMEOUT` | `wait-stable`: the region kept changing. `wait-for`: the condition did not hold in time; `detail.observed` says what was seen, `detail.failShot` is a small image. | read detail.observed; smaller region or longer --timeout | 1.4 |
| `EXPECT_FAILED` | A `sequence` step's expect check did not hold; steps after it did not run. | read error and failShot, fix the cause, rerun from failedAt | 1.5 |
| `PRECOND_FAILED` | A `sequence` step's precondition did not hold; the step did not run. | read error and failShot, fix the cause, rerun from failedAt | 1.5 |
| `CHECKPOINT_FAILED` | A `sequence` checkpoint did not hold. | read error and failShot, fix the cause, rerun from failedAt | 1.5 |
| `SETTLE_TIMEOUT` | A `sequence` step's settle wait ran out (the screen kept changing). | longer settle, or a smaller region to settle on | 1.5 |
| `STEP_FAILED` | A `sequence` step threw an error. | read error; rerun from failedAt | 1.5 |
| `BAD_ARGUMENT` | An option value is missing or invalid. | capabilities --command <name> (usage), or desktop-agent help | 1.6 |
| `REF_UNKNOWN` | No ref with that name exists in this server session. Refs are memory-only: they die with the server, and names are never reused. | store it again: links --refs for a page link, ref-put for a value | dev |
| `REF_EXPIRED` | The ref existed but its TTL has passed. An expired ref is never silently re-bound to another target. | store it again: links --refs for a page link, ref-put for a value (a longer --ttl if the work needs it) | dev |
| `REF_KIND` | The ref holds a different kind of target than the operation needs (link vs value). | ref-list shows each ref's kind; store the right kind | dev |
| `REF_WINDOW_GONE` | `open-ref`: the window the link ref was captured from no longer exists; nothing was clicked. | re-run links --refs in the current window | dev |
| `REF_TARGET_GONE` | `open-ref`: no element in the window still points at the ref's URL (the list changed); nothing was clicked. | re-run links --refs and pick the target again | dev |
| `REF_AMBIGUOUS` | `open-ref`: several elements match the ref's URL and text; refusing to guess, nothing was clicked. | re-run links and click the element id directly | dev |
| `DUPLICATE_OPERATION` | An action with this operationId already has a journal entry showing it may have taken effect (ok / pass / fail / unknown); it was NOT executed again. | journal --operation <id> shows the recorded result; use a new operationId only for a genuinely new operation | dev |
| `TXN_PRECONDITION_FAILED` | `transaction`: a precondition definitively does not hold; the operation was NOT executed. `detail.preconditions` says which check failed and why. | fix the state (or the checks), then resend with the SAME operationId ? nothing ran, so the retry cannot duplicate | dev |
| `TXN_PRECONDITION_UNKNOWN` | `transaction`: a precondition could not be observed well enough to judge (incomplete scan, loading, missing source); the operation was NOT executed. | observe the target read-only (snapshot / verify), restore observability, then resend with the SAME operationId | dev |
| `DETECTOR_NOT_FOUND` | No detector with that id. | detector list | 1.6 |
| `DETECTOR_UNCALIBRATED` | The detector has no threshold yet (not calibrated, or calibration failed). | detector status <id> (says which samples are missing), then detector calibrate <id> | 1.6 |
| `DETECTOR_NO_FIRE_RIGHTS` | The watch would press or release keys, but its detector failed calibration. `detail.calibration` has the scores and the reason. | fix the detector (tighter rect, key color, look-alike negatives) and calibrate again; never lower the margin to force it | 1.6 |
| `DETECTOR_NOT_ARMED` | The detector passed calibration on samples but has not passed a live shadow trial; an acting watch is refused. | watch '[{"det":"<id>","shadow":true}]' --add, do the task, detector review <id>; or "allowCalibrated":true in the watch (your risk) | 1.7 |
| `DETECTOR_STALE` | The environment changed since calibration (window size, monitors/DPI, app version); `detail.changed` lists what. | detector sample <id> pos and neg now (1+ each), then detector verify <id> | 1.7 |
| `MEANING_REQUIRED` | `detector add` needs --meaning (what a fire means); --not-meaning is strongly recommended. | detector add <id> ... --meaning "..." --not-meaning "..." | 1.7 |
| `ANCHOR_NOT_FOUND` | No visible, non-minimized window matches the anchor (process name, title part or hwnd). | windows; use the process name of the target; restore it if minimized | 1.7 |
| `RECT_OUTSIDE_ANCHOR` | With --anchor, rects are client-relative and must lie inside the window's client area. | windows shows "client" [x,y,w,h]; subtract its x,y from screen coordinates | 1.7 |
| `RECT_OUTSIDE_IMAGE` | `detector sample --file`: the detector rect is not inside the image. | pass --origin x,y (where the image's top-left is), or sample live without --file | 1.7 |
| `VERIFY_NEEDS_SAMPLES` | `detector verify` needs at least one positive and one negative sample taken in the current environment. | detector sample <id> pos / neg now, then detector verify <id> | 1.7 |
| `RECIPE_NOT_FOUND` | No recipe with that name. | capabilities (lists recipes) | 1.7 |
| `RECIPE_NO_DETECTOR` | This recipe's advice is to not build a pixel detector (a window or a region change is better observed another way). | read detail.advice and detail.steps | 1.7 |
| `RECORDING_NOT_FOUND` | No recording with that name. | detector record <name> --rect ... --for 60 (or list: detector recordings) | 1.7 |
| `GOAL_BUSY` | `goal-run` is exclusive: a goal run, an acting watch, a running plan or a competing desktop operation is active. | goal-status / watch-status show what is active; wait for it to end or stop it first | dev |
| `GOAL_TIMEOUT` | `goal-run`: the trigger detector did not fire before the deadline; nothing was sent. | goal-status shows the saved result; check the trigger detector and the deadline | dev |
| `GOAL_ABORTED` | `goal-run`: the run was aborted (stop condition, guard loss, cancel, or a refused send). `detail.reason` says which. | goal-status shows the saved result; fix the cause in detail.reason first | dev |
| `GOAL_UNCONFIRMED` | `goal-run`: the key was sent once, but the success detector did not observe success within withinMs. | goal-status shows the saved result; check the success detector and detail.missing | dev |
| `GOAL_NOT_FOUND` | `goal-status` / `goal-cancel`: no run with that id for that owner in this boot. | check --id and --owner; results live for one boot only (status shows data.instanceId) | dev |
| `GOAL_EXPIRED` | `goal-status` / `goal-cancel`: the run result was evicted (only the last 256 results are kept per boot). | the run is over; start a new run with a new runId if needed | dev |
| `GOAL_CAPACITY` | `goal-run`: the per-boot result and tombstone stores are full; new runs are refused. | restart the server to reset the run table | dev |
| `GOAL_ID_CONFLICT` | `goal-run`: the runId was already used in this boot with a different request. | use a new runId, or resend the identical request to attach to the saved result | dev |
| `GOAL_INSTANCE_CHANGED` | The instanceId belongs to a different server boot (the server restarted since it was issued). | status (read the new data.instanceId) and start a new run; old runs are never re-issued | dev |
| `GOAL_CLEANUP_FAILED` | `goal-run`: cleanup could not prove the run's keys were released and its registrations removed; the outcome is not counted as success. | release-all, then check watch-status (goal section) and held keys before any new input | dev |
| `NOTHING_TO_REVIEW` | The detector has no shadow fires. | watch '[{"det":"<id>","shadow":true}]' --add, then do the task | 1.7 |
| `IMPORT_CONFLICT` | A detector with that id exists already. | detector import <zip> --as <new id> (or --replace) | 1.7 |
| `SERVER_UNREACHABLE` | The client could not reach the server (not running, other port, other user). | status; start the server (desktop-agent serve, usually a scheduled task); check DESKTOP_AGENT_PORT | 1.7 |
<!-- /generated:errors -->

A watch that fires but may not act records an event with `blocked` instead of pressing anything:
`DETECTOR_NO_FIRE_RIGHTS`, `DETECTOR_NOT_ARMED`, `AGENT_STOPPED` (STOP file), `DESKTOP_LEASED:<holder>`, `DESKTOP_LOCKED`.

Errors without a `code` are older plain messages; read `error`. The client's exit code is 1 whenever `ok` is false.

## 6. Installing on a PC without network

If the kit is already somewhere on the PC (a clone, a ZIP, another copy), `git clone` is not needed:
see SETUP.md, "Installing without network". The install is complete when `doctor.ps1 -Deep` ends with `DOCTOR_OK`.
