# AGENTS.md — operating guide for AI agents using Agent Hands Kit

Written for any agent (Claude, Gemini, GPT, a local LLM, a future model) that picks up this kit
for the first time. Follow it as a procedure: the same steps should give the same result on any PC.

## 0. If you were asked to install the kit

A user may only say something like "Set yourself up to operate this PC. Apply <this repository>." That means:

1. Get the repository (clone it, or copy a local copy if you have no network) and follow [SETUP.md](SETUP.md) "Way C".
   Steps 0–2 (files, Desktop Agent, PowerShell tools) are required. Steps 3–5 only for apps the user actually has; ask if unsure.
2. Batch the commands that need the user's approval, and say so when you are waiting (`WAITING_FOR_APPROVAL <what>`).
3. Finish with `doctor.ps1 -Deep` and show the user its last line. Installation is done only at `DOCTOR_OK`;
   on `DOCTOR_FAILED`, act on its `next:` and run it again.
4. Tell the user in two or three lines what was installed and where (the home folder, the Desktop Agent path, the task name).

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

### 3c. Spend your turns on decisions, not on watching (v1.8)

Sections 3a-3b cover the mechanics. This section is about economy: a model that only takes screenshots
and sends one action per round trip spends most of its turns on work the server can do continuously.
Three habits fix that.

- **Batch with `step`.** Over HTTP/MCP, send a whole sequence in one `step` call: the server runs the
  actions, waits for the screen to settle, and returns one inline screenshot. Waiting is not an action:
  put `delay` on the following step (a key hold is a `keydown` whose `keyup` carries the delay).
  Keys go as `{"do":"key","chord":"ctrl+l"}`.
- **Read state as deltas.** The first `snapshot` in a delta session returns the full UI tree; later calls
  return only what changed since the revision you pass. On a real desktop app this cut the payload from
  16,731 to 1,047 bytes (about 94%). Take a full snapshot again only when you have lost the revision.
  (The macOS agent refuses delta parameters with an explicit `NOT_SUPPORTED_ON_MACOS` error instead of
  silently ignoring them.)
- **Delegate continuous work to the server.**
  - A target that moves (a game camera subject, a moving control): arm `follow` on its detector instead
    of correcting the aim from a screenshot every turn. Follow tracks with prediction (median error
    about 1 px in the kit's own measurements) while you think. A shadow watch never sends input;
    registering the watch as non-shadow is the switch that lets follow and programs move the mouse.
  - A fixed reaction ("when X appears, press Y"): a watch with `then`, or a local program, fires inside
    the server without spending one of your turns.
  - Waiting for a change: a watch event, not a screenshot polling loop.
- **Match the mouse to the app.** Apps read the mouse in one of two ways, and the wrong tool silently
  does nothing. Cursor-position apps (most game cameras, e.g. Genshin) read where the cursor is: use
  `{"do":"move","relative":true,"x":...,"y":...}` - `dx`/`dy` keys are ignored. Split large moves into steps
  of 300 or less (games damp large single moves) and verify the heading after moving; sensitivity is
  not constant. Raw-delta apps (e.g. Cold Waters' external camera) read the movement amounts
  themselves: coordinate moves, relative moves and drags do nothing there; use
  `{"do":"mouse-stream", ...}`, which streams small relative deltas with a button held. Run a small test
  first to learn which type the app is.
- **Anti-patterns.** Polling screenshots to detect change; one round trip per click; steering a follow
  target by hand every turn; estimating coordinates from a downscaled screenshot for a consequential
  click (use `snapshot` elements or visual grounding); declaring success from the same screen you
  acted on, without a fresh look.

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
