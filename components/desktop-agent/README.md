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
| `snapshot [hwnd] [--max n] [--region x,y,w,h] [--diff] [--delta SESSION] [--baseline SESSION]` | Return the UI Automation tree or session changes (see below) |
| `click / double_click / right_click <id \| x y>` | For elements, the Invoke/Toggle pattern is used first; otherwise a coordinate click |
| `setvalue <id> <text>` / `scrollintoview <id>` | Set a value (direct input into a field) / scroll an element into view |
| `type <text>` | Unicode text input (SendInput, surrogate pairs supported) |
| `key <chord>` | e.g. `ctrl+s`, `alt+f4`, `vk:0x73`, `scan:0x3B` |
| `keydown / keyup <key>` | Press and release keys separately (modifiers or any key) |
| `hold <key> <ms>` | Hold a key for the given milliseconds. Returns the measured time and the error |
| `sequence --file steps.json` (or `--json`) | Run several steps precisely inside the server. Each step is `{"do":..., "delay":ms to wait first}`; returns the measured start time and duration of each |
| `move <x> <y>` / `move <dx> <dy> --rel` / `path <x,y> [...] [--duration ms]` / `drag <x1> <y1> <x2> <y2> [ms]` / `scroll <dx> <dy> [x y]` | Mouse absolute / relative / timed interpolated move through points, drag, wheel |
| `raw <down\|up> <vk> / scan:<code>` | One raw SendInput event (any VK / scan code, for cases the higher-level commands do not cover) |
| `clipboard get / set <text>` | Read and write the clipboard |
| `paste <text> / paste --file <f>` | [v1.1] Set → read back and verify → Ctrl+V, all inside the server (prevents cross-session accidents) |
| `click --ixy x,y --img WxH` | [v1.1] Give coordinates in an image (a downscaled screenshot) and the server converts them to real pixels |
| `stop-server` | Shut the server down safely (restart the task to bring it back) |
| `version` | [v1.4] Client version and paths (logs / shots / whether the token exists). Answers even while the server is stopped |
| `close <hwnd\|title> [--expect-process p] [--expect-title t] [--timeout ms]` | [v1.4] Close a named window with WM_CLOSE. Uses no keystrokes, so it needs no focus and cannot hit another window. An unsaved-changes dialog is reported as `CLOSE_BLOCKED` and never answered on its own |
| `focus <hwnd> --strict` | [v1.4] `FOCUS_FAILED` if the window could not be brought to the front. Sends nothing if it is already in front |
| `wait-stable [--rect x,y,w,h \| --window w] [--stable ms] [--timeout ms]` | [v1.4] Wait until drawing in a region stops (instead of a fixed sleep). Times out with `WAIT_TIMEOUT` |
| `windows [--process p] [--title t]` | [v1.4] Filter the list |
| `paste ... [--verify strict\|lenient] [--fallback none\|type]` | [v1.4] Read-back retries, refusal with a reason (`code`), automatic switch to typing. See below |
| `look [--window w] [--rect x,y,w,h] [--ocr [--lang ja]] [--elements n] [--windows n]` | [v1.5] Text-first observation in one call: front window, other windows, focused element, named controls (clickable ids), and with `--ocr` the OCR lines of the window/rect |
| `wait-for <condition> [--timeout ms] [--not]` | [v1.5] Wait until a condition holds: `--window-exists` / `--window-gone` / `--fg-title` / `--process` / `--uia-text` / `--text [--rect]` (OCR) / `--pixel x,y,#RRGGBB[,tol]` / `--cond '<json>'`. Timeout → `WAIT_TIMEOUT` with `observed` and a small `failShot` |
| `screenshot ... --changed [--reset] [--tol n] [--min-pixels n]` | [v1.5] Only the box that changed since this owner's last `--changed` shot of the same scope; no change → no image |
| `sequence ... [--quiet]` | [v1.5] Steps may carry `settle` (wait until still); conditions gain `windowExists` / `windowGone` / `text` (OCR) / `not`; a failure fails the request with that `code` (`ok:false`; the full report, `failShot` and any `failedCondition` trace ride in `detail`); `--quiet` returns only `{ok,executed,totalMs}` on success |
| `detector add <id> --rect x,y,w,h [--kind template\|color] ...` | [v1.6] Define a named screen test. `template`: normalized cross-correlation of a picture (`--template-rect` captures it now, or `--template f.png`), optionally on closeness to a text color (`--key-color`) and minus a look-alike (`--lookalike`). `color`: fraction of pixels near `--color` |
| `detector sample <id> pos\|neg [--file img --origin x,y]` / `detector calibrate <id>` | [v1.6] Store labelled samples (default: captured live, the same path the watcher uses), then calibrate. **Fire rights only if every positive beats every negative by `--min-margin` (0.05)**; the threshold is the midpoint |
| `detector probe [id ...]` / `detector list` / `detector remove <id>` | [v1.6] Scores now / definitions with calibration summaries / remove |
| `watch '<json>' [--add] [--interval ms]` / `watch clear` | [v1.6] Arm server-side reflexes: when a detector fires, release held keys, cancel the running plan, wait `settleMs`, press `then`. Checked every ~15 ms, independent of the caller |
| `plan '<json steps>' [--cancel]` | [v1.6] Asynchronous timed keys (`["w:300", {"key":"b","ms":80,"at":400}]`); returns at once. A newer plan or a firing watch with `then` or `releaseHeld` supersedes it (a follow-only watch does not); held keys are always released |
| `events [--since n]` / `watch-status` / `release-all [--clear-watches]` | [v1.6] What fired (with the keys sent), was blocked or saved frames / armed watches, tick cost, last scores, held keys / let go of everything |
| global `--compact` | [v1.5] Token-saving output (also `DESKTOP_AGENT_COMPACT=1`): one line, Japanese printed as is in UTF-8 instead of `\uXXXX`. Without it the output is unchanged (indented, escaped) |

### Offline shortcut suggestions

Run `desktop-agent suggest-key "次のタブ"` or `desktop-agent suggest-key "next tab"`
with a single quoted phrase. It returns `matched`, the proposed Windows
`chord` (null for an unknown phrase), and `sent:false`. This standalone
client command uses neither a server nor a model. It does not inspect
focus or execute suggestions. Conditions, negations and arbitrary key
names are outside its vocabulary. See the [offline comparison](../../tests/reflex-tick/COMPARISON.ja.md).

### Reference generated from the code (v1.7)

`desktop-agent capabilities` prints all of this as JSON, offline; `capabilities --task "<words>"` narrows it to what a
task needs. The tables below are generated from the same data (`check-docs.ps1` verifies them), so they cannot drift.

<!-- generated:commands -->
| Command | Use when | Gates | Since |
|---|---|---|---|
| `version` | check client version and paths (works offline) |  | 1.0 |
| `capabilities [--task "words"] [--command name] [--code CODE] [--markdown commands\|errors]` | find the commands and recipes for a task; look up an error code (works offline) |  | 1.7 |
| `suggest-key "phrase"` | suggest a Japanese or English shortcut offline without sending input |  | dev |
| `status` | server version, elevation, lock state, paths |  | 1.0 |
| `idle` | seconds since the user's last real input (is a human at this PC right now?) |  | 1.0 |
| `monitors` | screen layout and DPI |  | 1.0 |
| `windows [--process name] [--title text]` | list windows with hwnd, process, window rect and client rect |  | 1.0 |
| `look [--window w] [--rect x,y,w,h] [--ocr [--lang ja]]` | text-first observation of what is on screen, before any screenshot |  | 1.5 |
| `screenshot [--window w \| --client w \| --rect x,y,w,h] [--out p] [--format png\|jpg] [--scale s] [--changed] [--inline [--save]] [--image-out p] [--backend gdi\|dxgi-guarded [--after-change] [--dxgi-wait-ms n]]` | look at pixels; --changed returns only what changed; --inline returns the image as Base64 (1.7.1). --backend dxgi-guarded (opt-in; default gdi): use the GPU duplication frame only when it is a new dirty frame whose present time advanced, not black, differs from the last image when --after-change, and matches an independent GDI read of 8 rows and 8 columns; otherwise GDI is used. captureInfo.route says dxgi or gdi-fallback and reason says why |  | 1.0 |
| `snapshot [window] [--depth n] [--max n] [--region x,y,w,h] [--diff] [--query "words"] [--role Type[,Type]] [--limit n] [--skip-unchanged] [--if-hash H] [--delta SESSION [--since REV] [--wait-change MS] [--changes] [--mirror]] [--baseline SESSION]` | UIA controls with clickable IDs. To FIND something use --query (every word must occur in name/automationId/value, case-insensitive) and/or --role: only the matches come back (default 20, --limit up to 300), flat, ids still clickable -- far smaller than the whole tree. To POLL a window use --skip-unchanged: an answer identical to the last one for the same window and arguments becomes {unchanged:true, hash} (--if-hash H compares with your own earlier hash instead). Use --delta for session changes or --baseline to reset; add --changes for the compact operation list (v2: add with new:true / set with only the changed fields / del), --mirror to read the server's copy of the session tree without walking UIA. |  | 1.0 |
| `links [window] [--max n] [--contains text] [--refs [--ttl ms]]` | list the window's hyperlinks with their URLs and element ids (l1, l2, ...) in ONE call; the server walks as deep as the links sit, so no --depth is needed. To open an item in a web page or any dense list of links: run links, then click <id> ? the click runs the element itself (Invoke), no screenshot coordinates, so shifting rows cannot make it miss. Prefer this over coordinate clicks whenever the target is a link; verify the landing with snapshot (the new page's Document name and the item's own id must both match). |  | dev |
| `verify --file checks.json [--window w] [--detail L0\|L1\|L2\|L3] [--timeout ms]` | verify a landing or a form state server-side in ONE call instead of reading a snapshot: checks (1-16, each with id+kind) cover element-value, element-state, document-name, document-url, link-target, related-elements (author+body inside the SAME container), count, appeared-since (baseline = an earlier verify evidenceId), persisted (optional reload element to Invoke first), file-result and no-error. Verdicts are three-valued (pass/fail/unknown): absence-based verdicts are only definite on a complete scan with no loading indicator, otherwise unknown -- never treat unknown as success. L0 returns only verdict+per-check verdicts+evidenceId; a non-pass verdict auto-includes L1 details, --detail L2/L3 adds matched-element context/tree. --timeout re-evaluates every 250 ms until all checks pass. A check may carry "ref" instead of its expected value (document-url/link-target take a link ref; element-value/related-elements/file-result take a value ref) so the expected URL, id or body never has to be re-typed. Optional "ctx" {proc, step, trial, env, terminal} labels the call in the journal so recovery can be analysed per procedure step. |  | dev |
| `open-ref <ref>` | open a link stored earlier by links --refs: the server re-resolves the element by its stored URL inside the same window and Invokes it ? by identity, never by position, so list re-renders and row shifts cannot redirect it. Refs survive later links/snapshot calls (element ids do not). A target that vanished, a window that closed or a match that became ambiguous fails with a REF_* error and clicks nothing. | lease | dev |
| `ref-put --file f \| --value text [--name n] [--label l] [--kind value\|url\|file] [--ttl ms]` | store a long value (a draft body, a URL, a file path) server-side under a short ref so it never has to be re-typed or re-read: paste --ref enters it, verify checks can compare against it via "ref", ref-get reads it back. Names are never reused; the default TTL is 30 minutes. |  | dev |
| `ref-list [--all]` | list the stored refs (name, kind, label, target id, expiry) WITHOUT their payload values, so choosing a ref costs a few tokens. --all also shows expired ones. |  | dev |
| `ref-get <ref>` | read back one stored ref's payload (a link's URL or a value's text) for the rare case it is genuinely needed outside the server. |  | dev |
| `journal [--since seq] [--for-action a] [--operation id] [--limit n] [--recovery]` | the server's own structured record of operations and their results (ok / pass / fail / unknown / error, with the error code) ? check what already ran before resuming or retrying. Entries carry phase (pre / maybe-sent / confirmed), the server-measured elapsedMs, and the caller's ctx labels (proc / step / trial / env) when sent. With "recovery": true the journal instead returns recovery episodes: every failed procedure step classified by what the journal itself shows made it recover (time-only / research-same-target / env-change / unresolved / unclassified). Actions sent with an operationId are refused as DUPLICATE_OPERATION once a prior entry shows they may have taken effect; payloads (typed text, stored values) are never recorded, only labels and lengths. |  | dev |
| `transaction --file txn.json [--window w]` | run ONE effectful operation as a verified contract, in one call: preconditions (verify checks) are confirmed first ? if they fail or cannot be observed, NOTHING runs (TXN_PRECONDITION_*, and the same operationId may be corrected and resent); then a write-ahead journal entry is written and the operation executes exactly once; then postconditions (verify checks) arbitrate the outcome: confirmed / postcondition-failed / outcome-unknown. outcome-unknown is never retried automatically ? read the journal and the real state, then decide. operationId is required and journal-guarded across restarts and crashes. The operation is any single action body (click / paste / step / open-ref / setvalue ...); meta and async actions (journal, goal-run, program, transaction itself) are refused. txn.json: {operationId, window?, targetRef?, preconditions?, preTimeoutMs?, operation, postconditions?, postTimeoutMs?, receipt?: compact\|full}. | lease | dev |
| `pixel x y` | color of one screen point |  | 1.0 |
| `histogram [--rect x,y,w,h \| --window w] [--top n]` | dominant colors of a region (state check, key color for a detector) |  | 1.4 |
| `find-image --file t.png [--region r \| --window w] [--threshold 0.85] [--scales 1,1.25,1.5]` | locate an element by its picture (one-off; for repeated fast checks use a detector) |  | 1.0 |
| `find-text <text> [--region r \| --window w] [--lang ja-JP]` | locate visible text by OCR |  | 1.0 |
| `wait-stable [--rect r \| --window w] [--stable ms] [--timeout ms]` | wait until a region stops changing (instead of sleeps) |  | 1.4 |
| `wait-for --window-exists t \| --window-gone t \| --fg-title t \| --text t \| --pixel x,y,#RRGGBB \| --any json [--stable-ms n] \| --wait-policy signal [--stable-ms n] [--timeout ms]` | wait for a condition or the first matching alternative; waitPolicy=signal (SPEC-3, wait.signal.v1) wakes on WinEvent/UIA notifications with the 150ms periodic check kept as fallback, per-step via waitPolicy on sequence/step precond/expect |  | 1.5 |
| `focus <hwnd\|title> [--strict]` | bring a window to the front | lease | 1.0 |
| `close <hwnd\|title> [--expect-process p] [--expect-title t]` | close a window safely (no keyboard, no focus needed) | lease | 1.4 |
| `click <elementId> \| click --xy x,y \| click --anchor w --rel dx,dy [--button b] [--count n]` | click a control or a point | lease hwnd | 1.0 |
| `type <text>` | type Unicode text | lease hwnd | 1.0 |
| `paste <text> \| paste --file f \| paste --ref r [--verify strict\|lenient] [--fallback type]` | enter long text through the verified clipboard; --ref pastes a value stored by ref-put (or a link ref's URL) so the text itself never travels again | lease hwnd | 1.4 |
| `setvalue <elementId> <text>` | write a field's value directly through UIA (the most reliable entry of all when the element exists) | lease hwnd | 1.0 |
| `scrollintoview <elementId>` | scroll an element into view through UIA | lease hwnd | 1.0 |
| `clipboard get \| clipboard set <text>` | read or write the clipboard itself (same session only; another session's clipboard does not reach the user's apps) |  | 1.0 |
| `key <chord>` | press a key or chord (ctrl+s) | lease hwnd | 1.0 |
| `hold <key> <ms>` | hold a key for an exact time (blocks until done) | lease hwnd | 1.0 |
| `keydown <key>` | press a key down and keep it down (pair with keyup; in a step, a hold is a keydown whose keyup carries the delay) | lease hwnd | 1.0 |
| `keyup <key>` | release a key held down by keydown | lease hwnd | 1.0 |
| `move x y \| move dx dy --rel [--steps n] [--interval-ms ms]` | move the cursor to a screen point; --rel sends a raw relative delta (game camera look, works with a hidden cursor); --steps n (1.7.1) splits it into n parts sent --interval-ms apart (default 10; n<=1000, total<=10 s) for smooth, even turns | lease hwnd | 1.0 |
| `drag x1 y1 x2 y2 [--button b]` | drag the pointer from one point to another (in a step, drag also takes a duration in ms) | lease hwnd | 1.0 |
| `scroll x y [--delta n] [--horizontal]` | wheel-scroll at a point; in a step the form is {"do":"scroll","dx":n,"dy":n,"x":n,"y":n} and the x/y are required there | lease hwnd | 1.0 |
| `path x,y [x,y,pressure ...] [--duration ms] [--profile p] [--peak n] [--pressure n]` | a timed interpolated move through points over --duration ms (default 500); with pressure options the same path draws as a pen stroke | lease hwnd | 1.0 |
| `raw '<json events>' \| raw --file f.json` | low-level SendInput events when no command fits, e.g. holding a mouse button: {"kind":"mouse","flags":f,"dx":n,"dy":n,"data":n} with MOUSEEVENTF bits (1 move relative, 2/4 left down/up, 8/16 right down/up, 0x800 wheel by data, 0x8000 absolute: pixel "x"/"y" are converted); {"kind":"key","vk":n\|"scan":n,"flags":n,"down":true\|false} | lease hwnd | 1.0 |
| `mouse-stream dx dy [--step n] [--interval-ms ms] [--button none\|left\|right\|middle] [--pre-ms ms] [--post-ms ms] [--no-coalesce]` | 1.7.2: press a button (optional), stream relative mouse deltas of at most --step counts (default 4) every --interval-ms (default 8), release the button, all in one action (sequence/step can use it as {"do":"mouse-stream","dx":n,"dy":n,...}); for apps that read the mouse's movement itself (raw input / DirectInput, e.g. an orbit camera dragged with a held button) where move/drag do nothing. --pre-ms/--post-ms (default 50) hold the button before/after the motion; <=5000 events, <=15 s | lease hwnd | 1.7.2 |
| `pen-down x y [--pressure n]` | touch the virtual pen down at a point (pressure 0-1024; pen and mouse are exclusive, a second pen-down is an error) | lease hwnd | 1.4 |
| `pen-move x y [--pressure n]` | move the touching pen to a point | lease hwnd | 1.4 |
| `pen-up` | lift the virtual pen | lease hwnd | 1.4 |
| `pen-stroke x,y [x,y,pressure ...] [--duration ms] [--profile taper\|taper-in\|taper-out\|constant] [--peak n] [--pressure n]` | draw a whole pen stroke through points in one call (the reliable way; per-point pressure wins over the profile preset) | lease hwnd | 1.4 |
| `program --file graph.json [--dry-run] [--hwnd n --owner name]` | bounded state machine with guarded inputs and timeout recovery | lease hwnd | 1.8 |
| `sequence <json> \| sequence --file f [--dry-run] [--quiet] [--inline]` | timed steps with checks and local choose branches; a failed check fails the request itself (ok:false with the code, the full report and any failedCondition trace in detail) | lease hwnd | 1.0 |
| `step ['<json steps>' \| --file f] [--client w \| --window w \| --rect x,y,w,h] [--settle-ms n \| --stable ms --timeout ms \| --no-settle] [--scale s] [--image-out p]` | act, settle, capture in ONE request: the low-latency loop for remote/game control (inline JPEG) | lease hwnd | 1.7.1 |
| `plan '<json steps>' [--cancel]` | asynchronous timed keys (returns at once); a newer plan or a firing watch supersedes it | lease hwnd | 1.6 |
| `guarded-plan '<json steps>' --hwnd n [--takeover-px 12]` | timed keys with pointer takeover and continued guard checks | lease hwnd | dev |
| `release-all [--clear-watches]` | release every key a plan holds (and disarm watches) | lease | 1.6 |
| `watch '<json array>' \| watch --file f [--add] [--interval ms] \| watch clear` | react in milliseconds when a detector fires: press keys, shadow-trial a detector, check an expected outcome ("expect":{"det":d,"withinMs":2000,"minScore":0.5 if d is not calibrated yet}); "edge":true fires once per appearance (default for shadow) | lease | 1.6 |
| `watch-status` | armed watches, best score so far, tick cost |  | 1.6 |
| `goal run --file <json> \| goal status --id <runId> \| goal cancel --id <runId> [--owner o] [--instance id]` | SPEC-1: one request that registers detectors, waits for the trigger, sends the recipe's single key once, confirms on a different detector and cleans up (v1: gym-enter-v1, reflex-gym Enter); exclusive reservation; a disconnect does not cancel it, goal-status re-attaches within the deadline | lease | dev |
| `events [--since n] [--limit n] [--wait-ms n]` | read a page of watch events or wait for new ones |  | 1.6 |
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
server to revert. The normal interval range is 10–1000 ms.

For a 15 ms interval and 9.2 ms of work, periodic mode requests 6 ms of sleep. Overruns yield at
least 1 ms and never trigger catch-up bursts. Windows scheduling may add delay. Test with shadow
watches first, since higher sampling rates can increase CPU use and change how often a watch fires.
To measure observed frequency, divide the change in `watch-status.ticks` by elapsed seconds over
a steady run. `tickMsMean` excludes sleep. Neither measurement includes the app's response to input.

From the repository root on Windows with .NET 10, run
`dotnet run --project tests/reflex-tick -c Release`. This offline test uses synthetic bitmaps,
never sends input, and reports managed allocations and p50/p95/p99 for color scoring alone.

#### Optional Windows speed profile

The [speed guide](../../desktop-agent-macos/mcp/ADAPTIVE.md#speed-profile)
covers sharedFrame screenshots, batchProperties snapshots and bounded
single-target follow. For explicit dxgiLive follow, watch-status reports
lanes and dxgiLive. Ordinary acting watches keep their existing route.
An eligible shadow watch can also use cleanRegions with AHK_WATCH_REGIONS=1.

#### Experimental DXGI capture for shadow watches (Windows x64)

Build locally with the Visual Studio C++ x64 tools and Windows SDK including
`fxc.exe`. The build embeds the compiled compute shader in the optional native
library. Build the DLL separately from .NET. From the repository root in PowerShell:

```powershell
dotnet build tests/reflex-tick -c Release
$out = 'tests\reflex-tick\bin\Release\net10.0-windows10.0.19041.0\win-x64'
.\components\desktop-agent\dxgi\build.cmd $out
& "$out\ReflexTickTests.exe" --live --dxgi
```

Expect `DXGI_BUILD_OK` and `REFLEX_TICK_OK`. Run in an unlocked interactive session.
`--live` measures GDI at (0,0), 520×170, with simulated periodic waits. Zero means
uncapped. `--dxgi` checks two overlapping crops, counts new desktop images for five
seconds, then times the shadow capture and scoring loop for five seconds. Neither
benchmark saves pixels or sends input. Copy timings begin after acquisition. Loop
rates include waits and can include repeated screen contents. They do not measure
input latency. Use a moving desktop for meaningful update counts.

To try the backend, place `ahk_dxgi.dll` beside the matching server executable
(`dotnet publish` builds it into the publish output automatically when the Visual
C++ tools are installed; without them, run `dxgi\build.cmd <out dir>` by hand) and
set `AHK_WATCH_DXGI_SHADOW=1` in the server environment before startup. With `AHK_WATCH_PERIODIC=1` also set, an all-shadow list accepts intervals
down to 4 ms. Mixing in an ordinary non-shadow watch restores GDI and the 10 ms minimum. An exclusive dxgiLive follow has its own guarded route.
Unset the DXGI variable and restart to disable. Ordinary shadow review and image
retention still apply to real watches. Validate detector scores against GDI before
relying on reviews, especially with HDR or overlays.

One unrotated primary output is supported. Each tick waits up to 1 ms for a desktop
update, shares the GPU texture across regions and reads crops back for CPU scoring.
With edge watches only, a timeout, cursor-only update or masked frame skips primary
output scoring until a new image arrives or 100 ms elapse. This can delay detection
after a configuration change on a static desktop. Expiration still runs every tick.
Level watches, periodic refreshes and regions outside the output use GDI when
DXGI has no usable image. Skips count toward ticks but never count as new scores.
Device failure or a missing DLL falls back to GDI with a five-second reopen delay.
The device closes on idle. In `watch-status`, `dxgiShadow` indicates eligibility,
`dxgiFrames` counts acquired desktop images, `dxgiFallbackCrops` counts GDI crops
on that path, `dxgiSkippedScores` counts skipped detector evaluations, and
`dxgiErrors` and `dxgiLastError` report backend failures.
Counters are cumulative for the server lifetime.

#### Frame-paced shadow monitoring

Set all three variables in the server environment before starting it:

```powershell
$env:AHK_WATCH_DXGI_SHADOW = '1'
$env:AHK_WATCH_PERIODIC = '1'
$env:AHK_WATCH_DXGI_EVENTS = '1'
```

Select `--interval 4` with only edge-triggered shadow watches. In this combination
4 selects frame pacing. It is no longer a minimum time between samples. The watcher
blocks for up to 8 ms in DXGI, immediately requests the next frame after processing,
and yields 1 ms after sub-millisecond ticks to bound cursor-only bursts. The wait
counts toward `tickMsMean`. Other intervals, level watches and acting watches retain
their usual scheduling. During device backoff the watcher uses periodic GDI.
`watch-status.dxgiEvents` reports eligibility. Check `dxgiFrames` and `dxgiErrors`
for actual backend activity. Unset the events variable and restart to revert.

To compare the schedules, run `& "$out\ReflexTickTests.exe" --probe` using the
build above. A 128×16 marker near the primary display's upper left changes once
per compositor flush for about 13 seconds. Keep it unobstructed. The probe uses
the same pacing, capture and scoring functions as the watcher without registering
watches, saving images or sending input. It counts unique submitted marker IDs,
gaps between observed IDs, duplicates and invalid reads. Gaps may include draws
coalesced by the compositor. See [local results](../../tests/reflex-tick/RESULTS.md).

#### Optional asynchronous GPU readback

Rebuild the native DLL with the matching source before enabling this experiment.
Set `AHK_WATCH_DXGI_ASYNC=1` alongside the three frame-pacing variables above.
It requires one edge-triggered shadow watch at interval 4 on the primary output
and a D3D11 device supporting fences. Other watch combinations retain their
existing capture path. Leave the variable unset for the lower-latency synchronous
path measured on the test PC. Restart the server after changing its environment.

The watcher uses up to three staging textures. With no backlog it waits up to
1 ms on a GPU fence. Outstanding transfers shorten the next DXGI acquisition
timeout to 1 ms. The newest completed crop wins. Changes to the watch or region
invalidate outstanding results. A nonblocking Map can defer a read. A crop aged
16 ms or more is discarded, and an unsignaled fence after 250 ms of polling
triggers device recovery with GDI fallback. These are software thresholds,
not guaranteed wake-up deadlines.

`watch-status.dxgiAsync` reports eligibility. `dxgiDelivered` counts completed
crops used by this path, `dxgiDropped` counts superseded, invalidated or expired
completions, `dxgiQueueFull` counts incoming frames skipped for lack of a free
slot, and `dxgiDeferred` counts reads postponed after a busy Map. In-flight
work abandoned on device teardown is outside these counts. Run
`& "$out\ReflexTickTests.exe" --pipeline` for a local synchronous / asynchronous
comparison. The benchmark includes time spent waiting across ticks.

#### Automatic GPU color scoring

Rebuild the native DLL and set `AHK_WATCH_DXGI_SHADOW=1` and
`AHK_WATCH_AUTO_COLOR=1` before server startup. Use one edge-triggered shadow
color watch on the primary output, without tracking. Leave
`AHK_WATCH_DXGI_ASYNC` unset because asynchronous crop delivery takes priority.
Other watch types keep their existing path. Unset the auto-color variable and
restart to revert. CPU scoring remains the default.

On eligible DXGI frames the server alternates nine CPU and nine GPU samples.
The timed work includes crop transfer for CPU and reading one 32-bit count for
GPU. GPU wins only if its median is more than 10% lower. Selection repeats
after 300 decisions or three consecutive scoring times over 5 ms. A GPU score
still waits for GPU completion. The first GPU observation in each sampling
round and potential rising edges are checked on CPU against the same frame.
Review crops are preserved. A count mismatch or unsupported backend disables
GPU scoring for the watch. Re-register the watch to retry.

`watch-status.autoColor` shows mode, error, CPU and GPU evaluation counts,
cross-checks and avoided crop transfers. These counters are per watch. A
cross-check increments both evaluation counts. Run
`& "$out\ReflexTickTests.exe" --gpu-color` to compare exact scores, timings
and automatic selection with a small moving marker. The harness reads desktop
regions up to 1920×1080 without saving images or sending input.

#### Automatic GPU point extraction

For a single edge-triggered shadow color watch with `trackMs`, rebuild the DLL
and set `AHK_WATCH_DXGI_SHADOW=1` and `AHK_WATCH_AUTO_TRACK=1` before starting
the server. Leave asynchronous crop delivery off. This switch is independent
of `AHK_WATCH_AUTO_COLOR`, which controls watches without tracking. Unset
the tracking switch and restart to return to CPU tracking.

The shader emits a count and up to 4,096 packed pixel coordinates in a
16,388-byte buffer. The CPU labels connected regions within their bounding
box and runs the same ambiguity, prediction and follow rules as CPU tracking.
If the count exceeds capacity, the CPU processes the complete crop from the
same frame. The selector includes that fallback cost in GPU sampling.
`watch-status.autoColor.pointOverflows` counts these cases. The normal
cross-checks compare area and centroid as well as the color fraction.
Any mismatch switches the watch to CPU.

Run `& "$out\ReflexTickTests.exe" --gpu-track` for a moving marker,
occlusions, similar-color distractions, capacity checks and automatic
selection with follow output. The comparison reads regions up to 1920×1080
without saving images or sending input.

Run `& "$out\ReflexTickTests.exe" --cpu-regions` for a CPU-only sweep of
1080p synthetic frames with zero through 65,536 matching pixels. Expect
`CPU_REGIONS_OK`. Large regions start with a pooled list of up to 4,096
coordinates. On overflow the scanner restores complete rows into a mask
and resumes at the row that filled the list. This preserves the full count
and connectivity across the transition.

Run `& "$out\ReflexTickTests.exe" --watch-buffers` to isolate registration
snapshots, detector deduplication and score storage. This in-memory replay
checks that a warmed watcher can reuse its collections without allocating.
It excludes capture, scoring, logging and input. Expect `WATCH_BUFFERS_OK`.

With an updated DLL, automatic color selection queues a required verification
crop before GPU scoring when the crop is missing. It reuses the same staging
texture and invalidates the region on frame release. With older DLLs the
normal copy still works. Add `--prefetch` to `--multi` or `--multi-60` to
compare this order on every frame of the CPU/GPU validation probe.
Compare the combined loop p95. The GPU phase includes waiting for earlier
work on the same context, so individual phase times shift with the order.

Run `& "$out\ReflexTickTests.exe" --resources` with a freshly built native DLL
to compare process CPU time per frame, working set, private bytes, managed
allocations and DXGI local/non-local memory. It checks a synthetic 1080p
marker, then reuses one primary desktop frame for GPU scoring and tracking.
It sends no input and saves no images. Expect `RESOURCE_PROBE_OK`.
Compare repeated runs on the same hardware and region alongside p95 latency
and matching accuracy. The idle line covers only the sleeping test process.
See [local results](../../tests/reflex-tick/RESULTS.md#resource-cost-of-color-tracking).

#### Color tracking and prediction

For a calibrated color detector, add `trackMs` (integer 0–100) to a shadow watch.
Example JSON for `watch --file`:

```json
[{"id":"follow","det":"marker","shadow":true,"trackMs":10,"edge":true,"saveFrames":false}]
```

The normal color fraction still determines fires. Tracking shares that pixel scan,
requires the score to meet the detector threshold and selects the largest
four-connected matching region of at least four pixels. If another region is at
least half its size the observation is ambiguous and tracking stops. Tracking
cannot press keys. Standard shadow fire review still saves the detector crop,
even when extra frames are disabled.

Read `watch-status.tracks.follow` for the current centroid (`x`, `y`), predicted
position (`futureX`, `futureY`), area, sample count, lead and age in milliseconds.
Coordinates are relative to the detector rectangle. The lead starts at capture,
so account for age when consuming a snapshot. A missing or 100 ms old position
is null. The predictor fits a constant velocity over up to six timestamped
observations, needs three to extrapolate and clips predictions to the crop.
Loss, large jumps and gaps of at least 100 ms reset the fit. Reversals and
occlusion can reduce accuracy. `events --since` reports observed visibility
transitions as `track-found` and `track-lost` without per-frame position events.
Snapshot expiry alone emits no event.

Run `& "$out\ReflexTickTests.exe" --track` for two simultaneous feedback loops
inside a 320×72 test window. Both read the target and their own marker from
captured pixels. Orange follows the current position, cyan follows a 10 ms
forecast. The probe moves only its own markers and does not inject input.

#### Follow with real mouse input (opt-in)

A shadow watch with `follow` only publishes the correction. To send it as relative
mouse movement, register the same follow on a **non-shadow** watch and add
`follow.input`. Shadow watches reject `input`, and a non-shadow follow without it is
refused, so existing calls keep their behavior.

```json
[{"id":"aim","det":"marker","trackMs":0,"requireHwnd":123456,"releaseHeld":false,
  "follow":{"confirmFrames":2,"maxStepPx":20,"deadbandPx":2,"input":{"gain":0.5,"maxCounts":20}}}]
```

`gain` (required, 0 < gain <= 8) converts pixels to mouse counts and `maxCounts`
(1..1024, default 64) caps each move. Fractions carry over between frames and reset
on loss. The watch needs `requireHwnd` and the rights of an acting watch (armed
detector or `allowCalibrated`). Each correction goes to the plan scheduler, which
checks the foreground window, the lease, the stop file and the lock state right
before sending it. A correction still unsent when the next one arrives is
superseded. A follow watch defaults to `once:false`. `watch-status.follow.<id>.input`
counts `corrections`, `sent`, `superseded` and `blocked` (with `lastBlock`) and sums
`totalDx`/`totalDy`. Mouse acceleration applies to these relative moves, so tune
`gain` on the target.

#### Reflex thread scheduling (opt-in, not a proven fix)

Watcher frames over 5 ms were measured to be scheduling delays, not CPU work: the
thread ran for under 1 ms of a 5-13 ms frame, no GC ran in it, and the wait sat
mostly in the DXGI copy. They appeared only while other programs kept every core
busy (none at idle). Optional settings exist for this, **all off by default**:

- `AHK_REFLEX_MMCSS=1`: the watcher and plan threads join the MMCSS "Games" task
  (otherwise they stay AboveNormal), and the GC runs in `SustainedLowLatency`
  while watches are armed.
- `AHK_REFLEX_THROTTLE=0`: the server opts out of Windows 11 power throttling
  (EcoQoS and ignored timer resolution for a hidden process).

In an interleaved A/B (old and new alternating run by run) these settings did
**not** reduce the spikes under load reproducibly (60 Hz: 1/5000 frames over 5 ms
without them, 3/5000 with them). At idle the p95 and maximum were only slightly
lower (60 Hz p95 2.168 -> 2.114 ms, max 4.518 -> 4.228 ms; 170 Hz p95 1.173 ->
1.069 ms, max 4.274 -> 3.194 ms), with no frames over 5 ms either way. See
[RESULTS.md](../../tests/reflex-tick/RESULTS.md#reflex-thread-scheduling).

GPU tracking preparation (`AHK_WATCH_PREPARE_TRACK`) stays off by default: it runs
on the watcher thread in the first tick (6-18 ms measured) and saves only about
2 ms on the first frame, so it adds to the first decision instead of removing it.
`boundedGpu` is a tail cut, not a speedup: at idle the GPU wait never reaches
`maxDecisionMs`, so results match the unbounded path; under CPU load its event
wait can be slower.

#### Multiple objects in one color region

Add `trackCount` (integer 2–8) to a calibrated shadow color watch with
`trackMs`. For example, use this array with `watch --file`:

```json
[{"id":"group","det":"marker","shadow":true,"trackMs":10,"trackCount":3}]
```

`watch-status.objects.group` contains visible objects with IDs, centroids,
areas, ages and forecasts in crop coordinates. The IDs are local to this
watch registration. `object-found` and `object-lost` report visibility changes
with `objectId`. A short disappearance may produce another found event with
the same ID. Read the snapshot for motion updates.

The detector threshold applies to the entire region. CPU labeling keeps the
largest four-connected regions of at least four pixels. Matching uses a
one-to-one assignment based on predicted position and area change. Missing
objects disappear from the visible list immediately. Their slots stay reserved
for up to 100 ms after the last sighting. After that interval the next observation
gets a fresh ID. A lost anchor or capture error clears association history.
When fewer regions are visible than there are tracks, multiple tracks that
predict the same nearby region can leave it unassigned until separation.
Overlaps and abrupt direction changes can still swap IDs.
This mode retains the existing single-target
summary and does not enable input. With automatic GPU tracking enabled,
the same sparse point extraction can supply multiple objects. CPU verification
compares the complete ordered candidate list, including areas and centroids.
A disagreement returns the CPU candidates and disables the GPU path for this watch.

Run `& "$out\ReflexTickTests.exe" --multi` for a 500-frame crossing test on
a 320×72 marker window. Each live frame checks the GPU candidates against
the CPU reference. GPU timing starts after the reference readback and includes
association. Three markers compare no prediction, a fixed 10 ms prediction
and adaptive prediction (two frames, 30 ms cap).
The probe reads the markers back from the desktop and updates them locally.
Use `--multi-60` to pace draws at 60 Hz with a one-frame adaptive horizon
and a shorter disappearance of the third object. Both tests leave the system
pointer alone. The default offline suite also checks eight-object
capacity, short occlusions, expiry and reset.

#### Read-only foreground benchmark

Use `& "$out\ReflexTickTests.exe" --observe-window <hwnd> <pid>` with
the numeric foreground window and process IDs from `desktop-agent windows`.
This five-second test requires the client to be on the primary display.
It checks foreground identity, window geometry and STOP, scores near-white
pixels in a centered region up to 1280×720, and compares every tenth sample
with the CPU. It saves no images and sends no input. Desktop update counts
include compositor changes and are not a measurement of the application's FPS.
Rebuild the native DLL before running this probe. It reports nearest-rank
latencies from both DXGI LastPresentTime and the return of Acquire to the
end of scoring, plus presentation intervals. The skipped count sums extra
accumulated updates after the initial frame. None of these measures input
delivery or physical display latency.

#### Local follow program (shadow only)

Add `follow` to a tracked color watch to compute a bounded correction from
the crop center to the predicted centroid. Example for `watch --file`:

```json
[{"id":"follow","det":"marker","shadow":true,"trackMs":10,
  "follow":{"confirmFrames":3,"maxStepPx":12,"deadbandPx":1}}]
```

An empty object selects the defaults shown. Confirmation accepts 2–6 observations,
the Euclidean step limit accepts 1–256 pixels, and the deadband accepts 0–256
pixels. All values are integers. This program emits no keyboard or mouse input.
Normal shadow review and crop retention still apply.

Optional `follow.leadFrames` (integer 1–3) estimates the time until a
correction becomes visible. Choose the number of observed updates between
a decision and its visible effect in your application. For example:

```json
[{"id":"paced","det":"marker","shadow":true,"trackMs":30,
  "follow":{"leadFrames":1,"maxStepPx":24}}]
```

With this option, the correction uses the mean of the last two observation
intervals times `leadFrames`, plus elapsed time from observation to decision.
`trackMs` caps this horizon. The watch still reports the original fixed
forecast in the tracking summary. Read `watch-status.follow.paced.effectiveLeadMs`
for the horizon used by the controller. By default, prediction requires three
consecutive observations after any loss. A reversal uses the most recent interval for
velocity. The frame count is a configuration choice, not a measured game delay.
Omit `leadFrames` to keep the fixed forecast.

For low-latency shadow tracking, `"follow":{"confirmFrames":2,"leadFrames":2,"earlyLead":true}`
allows the second fresh observation to use the single interval since the
first. The next update returns to two intervals. This is more sensitive to
noise immediately after a loss. Enabling it requires two-frame confirmation
and an explicit `leadFrames`. The crop, horizon, step and deadline limits
still apply. No command is issued during loss or confirmation.

Compare `--multi` or `--multi-60` alone, with `--two-confirm`, and with
`--early-lead` (includes two-frame confirmation). The restart report splits
the first three following samples according to whether the first new command
has reached the screen. Use `--association` to measure tracker setup bytes
and 10,000 updates with three and eight separated objects. This last test
runs entirely in memory.

Set `follow.alignPx` (integer 1–256) to verify the actual displacement
from the crop center independently of prediction. For example:

```json
[{"id":"aim","det":"marker","shadow":true,"trackMs":30,
  "follow":{"leadFrames":1,"alignPx":2}}]
```

`watch-status.follow.aim.errorPx` is the measured Euclidean distance while
following. `aligned` becomes true after two consecutive following samples
within the radius and clears on the first miss, loss or expiry. Read
`follow-alignment` events for changes only. A forecast in range is insufficient.
An aligned moving object can still need a nonzero correction. This flag
does not grant permission to send input or establish application success.

Use `follow.maxDecisionMs` (integer 1–100) to reject observations whose
age at controller entry reaches that many milliseconds. For example, 5
rejects a sample that took 5 ms to arrive even at a 60 Hz cadence. The
controller drops alignment, stops correction and requires fresh confirmation.
Read `lateObservations` in the follow snapshot. This optional gate does
not change the 100 ms observation-gap timeout, bound the age of a later
status read, or include the application's response time.

For the single-watch automatic DXGI tracking path, add
`"boundedGpu":true` alongside `maxDecisionMs` to limit the GPU readback
wait. This is opt-in. Rebuild the native DLL first. The GPU path signals a
D3D11 fence, waits within the remaining observation budget and attempts
nonblocking reads. A timed-out sample stops correction and produces no
detector score. Its absence cannot rearm an edge. The next usable GPU
result must pass CPU verification. Check `gpuTimeouts` in the automatic
color route status separately from controller `lateObservations`.
Two timeouts during the nine GPU samples disqualify that round's GPU
median. In steady GPU mode, two misses in one 30-frame block trigger a
CPU recovery period of up to 30 frames before sampling again. The existing
latency spike rule can restart sampling earlier.
Timeouts can miss a brief appearance. Initialization, driver submission,
CPU fallback and validation can still run past the deadline. The controller
age check still applies. A missing export or unsupported fence switches
the route to CPU. This option does not accelerate other capture paths.

#### Local approach and verification stages

An optional array of one to eight `follow.stages` lets a shadow watch
change its step limit and verify a series of position goals locally.
For example, approach within 12 px, then stay within 2 px:

```json
[{"id":"approach","det":"marker","shadow":true,"trackMs":30,
  "follow":{"maxStepPx":24,"leadFrames":1,"maxDecisionMs":5,
    "stages":[{"withinPx":12,"holdMs":8,"stepPx":24},
              {"withinPx":2,"holdMs":8,"stepPx":12}]}}]
```

Each stage requires three integers. The radius `withinPx` is 1–4096 and
cannot increase. The dwell time `holdMs` is 1–10000. The correction cap
`stepPx` is 1 through the enclosing `maxStepPx`. Dwell starts on a measured
in-range observation and requires another in-range observation at or after
the requested duration. Predictions do not count. Leaving a radius restarts
that goal, and losing the target resets the whole sequence. Completion
persists only while the last goal holds. The last step cap remains active.

Read `watch-status.follow.approach` for one-based `stage`, `complete` and
measured `errorPx`. The event stream emits `follow-stage` only when the
stage or completion flag changes. All decisions run locally. These stages
only compute corrections and report observed positions, never send input.

When automatic GPU tracking is enabled, `AHK_WATCH_PREPARE_TRACK=1`
also runs the tracking shader on a synthetic green pixel when opening a
DXGI session. This moves part of the first GPU call into initialization.
It costs startup time, so it is disabled by default. Older native libraries
without the preparation export retain lazy initialization. A failed shader
check makes tracking fall back to CPU. Rebuild the native DLL to run the
current `--multi` and `--multi-60` probes, which always test preparation.

With `trackCount`, specify an initial selection circle in crop coordinates
using `seed` as [x, y, radius]. For example, in a 320×72 crop:

```json
[{"id":"pair","det":"marker","shadow":true,"trackMs":10,"trackCount":3,
  "follow":{"seed":[280,28,54],"maxStepPx":24}}]
```

Selection waits for a complete candidate list with exactly one tracked
centroid inside the circle. The first such observation pins the ID even
before confirmation. Read it from `watch-status.follow.pair.objectId`.
The circle no longer restricts motion after selection. Loss stops correction.
The same ID can resume after confirmation. If it expires or the anchor resets,
register a new watch to select again. Track IDs are estimates of identity.
The program does not switch to the largest region when the selected ID is absent.

`watch-status.follow.follow` (the last component is the watch ID) gives the state,
`dx`, `dy` and completed recovery count. Use `events --since` for `follow-state`
transitions. The program starts in `waiting`, enters `confirming` on detection
and reaches `following` after consecutive valid observations. Only this last
state can have a nonzero correction. Ambiguity, missing observations, a tracking
reset or a 100 ms timeout stop the correction. After loss, fresh observations
must pass confirmation again. The count measures returns to following after
previously following, excluding initial acquisition. A skipped DXGI tick does
not advance confirmation. For primary DXGI crops the age includes readback time.

Run `& "$out\ReflexTickTests.exe" --recover` to compare two 6.5-second runs
with 12 and 24 pixel step limits. The probe uses each follower's measured
horizontal position as its origin and applies corrections inside the test window.
It checks visibility loss, similar-color distractors and reacquisition.

#### Resident plan scheduler

`guarded-plan` gives a user a way to interrupt one keyboard plan by
moving the pointer. It requires a foreground HWND and nonempty steps.
For example, the following holds W for at most the scheduled 300 ms
before release is due:

```powershell
desktop-agent guarded-plan '["w:300"]' --hwnd <target> --owner me --takeover-px 12
```

The MCP request action is `guarded-plan` with `steps`, `hwnd`, `owner`
and optional integer `takeoverPx` (1–4096, default 12). Use a matching
development server. An older server does not implement this action.
The scheduler checks cursor displacement from the initial position and
foreground identity about every 2 ms while active. It also checks STOP,
lock and lease about every 8 ms and all guards before each press. Timing
depends on scheduling. A failed check cancels remaining presses, emits
`plan-aborted`, and immediately attempts to release held plan keys.
Starting or replacing a guarded plan releases the previous plan's keys.

This is not a global stop. Watches stay armed and can launch later plans.
Other software moving the pointer may trigger it. A captured or recentered
pointer, keyboard activity or movement between samples can go undetected.
Use the existing STOP mechanism for a persistent stop. No input hook,
keystroke recording or server-wide background polling is added.

The first nonempty plan starts one worker. It sleeps when idle and wakes on a
new plan, cancellation or a key deadline. Pending presses from an older plan are
discarded. Already-held keys retain their release deadlines unless cancelled
or pressed again. The latest press of the same key token owns its release.
At equal deadlines releases run first. Before each press the worker rechecks STOP,
the lease, desktop lock and any foreground restrictions. A failed gate aborts
pending presses. Releases remain scheduled. A failed release gets one automatic
retry after 100 ms. If it still fails, the key stays in `watch-status.held` for
`release-all` and new presses are blocked until the release succeeds.

`watch-status.lastWatchDispatch` reports the most recent acting watch's successful
first key-down, identified by `plan` and `origin`. `captureToSendMs` runs from
the return of that detector's GDI crop to successful SendInput return, including
scoring, guards and `requestedDelayMs` (settle plus first step offset). It does
not include game response. Blocked, release-only and shadow plans produce no
new sample. Compare plan IDs before attributing a sample to a fire.

For a desktop-safe approximation, run `& "$out\ReflexTickTests.exe" --dispatch`.
The marker probe uses DXGI, the worker and process-local runtime gates. Instead of
pressing keys it queues a callback on its own UI thread. This does not measure
SendInput. Ordinary acting watches use GDI. Explicit dxgiLive follow tries guarded DXGI first.

#### Live F24 input probe (explicit opt-in only)

This separate local test sends up to **60 real F24 presses**. It temporarily
focuses a dedicated 320×72 window. Windows SendInput is global. Check for
system-wide F24 shortcuts and leave the keyboard idle during the run. Obtain
the desktop user's permission before running it. Normal unit tests, `--probe`
and `--dispatch` never start this probe.

With the resident agent running and the matching native DLL built as above,
use `& "$out\ReflexTickTests.exe" --input-f24` as the sole argument.
The probe requires a free desktop lease. It requests a 45-second lease and
checks its owner before each trial. It checks STOP, lock state, foreground
window and modifier keys before key-down. Escape, other key activity, losing
focus, a missing release or missing screen acknowledgement aborts the run.
Focus changes can still race the final check. It never automatically retries
the experiment. An interrupted run may already have sent some presses.

The expected final marker is `INPUT_PROBE_OK` with exit code zero. The probe
requires matching sent, received and released counts plus a new visual
acknowledgement after each press. It runs 30 GDI trials followed by 30 DXGI
trials using a marker decoder and the resident scheduler implementation in
the test process. It does not enable acting DXGI watches in the server.
See [measurement boundaries](../../tests/reflex-tick/RESULTS.md#live-f24-input).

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
- **Everything is an event.** `events --since n` returns fires (score, threshold, requested keys, the plan id),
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

### Waiting for watch events

Use the `nextEvent` cursor from `watch-status` before the action you want
to observe. Pass it as `--since` to include notifications already queued.
Each response supplies the next unread cursor. Readers are independent.

```powershell
desktop-agent events --since 42 --limit 10 --wait-ms 3000 --compact
desktop-agent wait-for --any '[{"event":{"type":"track-found","id":"marker"}},{"event":{"type":"track-lost","id":"marker"}}]' --since 42 --timeout 3000 --compact
```

- `events` accepts `limit` (1–5000) and `waitMs` (0–60000). An empty wait
  returns `timedOut:true`. Without a cursor a positive wait starts at the
  current tail. A plain read still starts at the oldest available event.
- An event-only `wait-for` returns the earliest matching `event`, zero-based
  `matched` case, `next`, `dropped` and `waitedMs`. Use a mandatory `type`
  and optional exact fields such as `id`, `det`, `objectId`, `state`, `result`
  or `of` (fire sequence). Earlier cases win ties on one event. By default
  it waits for future events. `--timeout 0` checks only queued events.
  On `WAIT_TIMEOUT`, resume from `detail.next`.
- A nonzero `dropped` means history was lost. Recheck the current state.
  A fire may be blocked or shadow-only. Inspect the returned fields and
  use a confirmed outcome to verify success.
- Event waits use notifications, with no screen capture by the waiter.
  They are standalone reads. Event cases cannot be mixed with sampled
  conditions, stability windows or input branches.

### Local alternatives

Use `wait-for --any '[{"windowExists":"Error"},{"windowExists":"Complete"}]' --stable-ms 150 --timeout 3000`
to observe either outcome in one call. The result includes the zero-based
`matched` index and `waitedMs`. The JSON fields are `any`, `stableMs` and
`timeoutMs`. A timeout returns `WAIT_TIMEOUT` without an image in this mode.
Use ordinary `--cond` and `--not` separately from `--any`.

In a sequence, a `choose` step runs the first matching branch once. This
example leaves a completed task alone or saves a modified document.

```json
[{"do":"choose","timeoutMs":1500,"stableMs":100,"cases":[
  {"when":{"uiaText":"Saved"},"step":{"do":"noop"}},
  {"when":{"window":"*draft.txt"},"step":{"do":"key","chord":"ctrl+s","expect":{"not":{"window":"*draft.txt"}}}}
]}]
```

Use the target application's own observable conditions. Test with
`sequence --file choices.json --hwnd 12345 --owner job7 --dry-run`. The
choice preview only reports the selected branch. A live input branch
requires a bound foreground window. Element actions require a snapshot
of that window. The selected step can be `noop`, `key`, `type`, `hold`,
`click` (element only), `setvalue` or `scrollintoview`. Input steps accept
`expect` and `expectTimeoutMs`. Nested choices are rejected. Results include
`choices` with the step index `i` and case index `matched`, even in quiet mode.

Both forms support 1–16 ordered alternatives and the existing condition
keys. A change in the winning case or a missed sample resets stability.
Sampling pauses up to 100 ms, so brief transitions can be missed. Use a
reflex for frame-sensitive reactions. Timeout defaults to 5000 ms for
`--any` and zero for `choose` (one scan). The maximum is 60000 ms.
An unmatched choice stops the sequence before later steps.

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

### Narrowed search and unchanged polling (Windows)

Two ways to read far less than the whole tree (clean implementation of the
idea behind Orbiter's `ui_map(query)` / `skip_if_unchanged`, MIT):

- **Find**: `snapshot 12345 --query "save as"` (JSON `"query":"save as"`) returns only
  the elements whose name, automation id or value contains every word
  (case-insensitive), optionally `--role Button` / `"role":"Button,MenuItem"` to restrict
  the control type. Matches come back flat (no `p`/`d`), at most `--limit` (default 20,
  up to 300), with `matched` (total hits) and `more` (hits not returned). The ids are the
  same stable ids a full snapshot gives, so `click <id>` works directly. A narrowed search
  scans up to 1000 elements by default (pass `--max` to change it); `window` is reduced to
  `{hwnd, name, keptElements, truncated}`. Measured on Chrome: full tree 12,291 bytes,
  `--query 閉じる` 1,016 bytes with the same 6 elements as filtering the full tree.
- **Poll**: add `--skip-unchanged` (`"skipIfUnchanged":true`). Every such answer carries
  `hash`; when the answer would be identical to the last one for the same window and
  arguments, the agent returns only `{"unchanged":true,"hash":"…","hwnd":…}` (about
  80 bytes over HTTP; no foreground digest, no elapsedMs). The element ids from the last
  full answer stay valid. With several callers polling the same window, pass your own
  earlier hash as `--if-hash H` (`"ifHash":"…"`) instead of relying on the agent's memory.
  The tree is still walked each time (the saving is in what is returned, not in the walk).
- Neither option combines with `--delta`/`--baseline` (session deltas already return only
  changes); that is refused with `BAD_ARGUMENT`. Put the window before `--skip-unchanged`.

### Change lists and the server mirror (Windows, protocol v2)

The agent keeps, per delta session, a mirror of the tree it last answered with
(ids, parent ids and all fields). Two options use it (clean-room design; no code
or text from any AGPL project was consulted):

- `--changes` (`"changes":true`, with `--delta SESSION`): a delta is answered as one
  ordered operation list instead of full replacement rows, `{"v":2,"mode":"delta",
  "base":…,"revision":…,"changes":[…],"kept":N}`:
  - `{"op":"add","id":"d9","p":"d1",…fields…,"new":true}` — an element you have not
    seen; `new:true` is the **[NEW] marker**.
  - `{"op":"set","id":"d4","set":{"foc":1},"unset":["sel"],"p":"d2"}` — only the fields
    that differ; `unset` lists fields the element no longer has; `p` appears only when
    the parent id changed; `valChanged:true` when only the value beyond the 120-character
    preview changed.
  - `{"op":"del","id":"d7"}`.
  Apply them in order to your copy. `kept` counts unchanged elements. The first answer
  (and any baseline/reset) is `mode:"full"` with `elements`, as in v1. The matching is
  the same pass as v1, so v1 and v2 never disagree about which element is which.
  Measured: a focus change on one row sends one field instead of the whole row.
- `--mirror` (`"mirror":true`, with `--delta SESSION`): returns the stored mirror
  (`mode:"mirror"`, `elements`, `revision`) **without walking UIA** (3-4 ms instead of a
  350-650 ms Chrome walk). Use it when you lost your copy; it is as fresh as the last
  delta scan, so continue with `--since <revision>`.
- `status` lists `snapshot.changes.v2` (and `snapshot.query.v1`) in `features`.

### Guarded DXGI screenshots (Windows, opt-in, unverified on this PC)

`screenshot --backend dxgi-guarded` (`"backend":"dxgi-guarded"`; or `AHK_SHOT_BACKEND=dxgi-guarded`
in the server environment) tries the GPU Desktop Duplication frame and returns it **only** when
every check passes; otherwise it captures with GDI as before. GDI stays the default.

- **Dirty frame only**: a new frame since this route's last acquire (`AccumulatedFrames > 0`),
  with a present time that advanced. No new frame means GDI — the route never reuses an image.
- **Anomaly checks**: a black DXGI frame where GDI is not black; with `--after-change`
  (`"afterChange":true`, i.e. "I just changed the screen") an image identical to the last one
  returned for that rect; and an **independent GDI read of 8 rows and 8 columns** of the same
  rect that must match pixel for pixel (tolerance 3). The last check is what catches a stale
  surface carrying a fresh present time (the SPEC-5 failure), whatever the metadata says.
- The answer carries `captureInfo`: `route` (`dxgi` | `gdi-fallback`), `reason`, `requestQpc`,
  `presentQpc`, `acquireReturnQpc`, `accumulated`, `probeChecked`, `probeMismatch`, `dxgiMs`,
  `routeMs`, `qpcFrequency`. A fallback is journaled with its reason and the request's `ctx`.
  `--dxgi-wait-ms n` (0-200, default 0) lets the route wait for a frame before giving up.
- Status: on 2026-12-28 Desktop Duplication delivered **no frames** to a non-elevated process on
  this PC (all captures fell back to GDI, 0 stale in 400 induced changes). The DXGI route has not
  been exercised yet; see `tests/fresh-accept` for the 200-change acceptance to run elevated.

### Session snapshots (Windows, protocol v1)

Run `snapshot 12345 --delta job7 --compact` before and after an action.
Use `--baseline job7` instead to force a full result. Choose one of these
or the original `--diff`. Existing `--full` still adjusts depth and count.
The equivalent JSON request is
`{"action":"snapshot","window":"12345","deltaSession":"job7"}`.
Add `"resetDelta":true` to force a baseline. Use a distinct session name
(1–128 characters) per caller. Names separate state within the agent.

The first result contains `v:1`, `mode:"full"`, an opaque string `window`,
`revision` and `elements`. A subsequent `mode:"delta"` includes the previous
revision in `base`, full rows in `added` and `changed`, and IDs in `removed`.
Replace changed rows completely so omitted flags clear. Match by opaque
`id` and parent `p`. Sibling order alone is not a change. On a missed base,
request a baseline. The compact response omits foreground and timing data.

To verify an asynchronous operation in one request, pass the last received
revision and the time to wait for a change. For example, after revision 7,
use `snapshot 12345 --delta job7 --since 7 --wait-change 3000 --compact`.
The equivalent standalone JSON request is
`{"action":"snapshot","window":"12345","deltaSession":"job7","since":7,"waitChangeMs":3000}`.

- Both options are optional and require delta mode. A stale `since` returns
  a fresh full tree immediately. Replace the local tree, including IDs.
  Revisions are unique across agent restarts, so a `since` from an earlier
  agent process is always stale.
- A server without delta snapshots (an older Windows agent, the macOS agent)
  must not answer with a plain snapshot: the macOS agent refuses the options
  with `NOT_SUPPORTED_ON_MACOS`, and the CLI reports a reply without `v:1`
  and `revision` as `DELTA_NOT_SUPPORTED` (exit 1).
- The wait (1–30000 ms) pins the first resolved window. It returns on any
  observed change. Check the specific element and expected state before
  concluding the operation succeeded. A timeout returns `timedOut:true`,
  empty arrays and the unchanged revision. Retry with the same `since`.
- Local polling backs off from 50 to 400 ms between reads and releases
  the desktop command lock during delays. Short-lived changes can be missed.
  Waiting for the lock or completing a UIA read may exceed the requested time.
  Use a standalone snapshot outside a sequence for this option.

The 16 most recently used combinations of session, window, depth, maximum
and region are held in agent memory. Restart, eviction or a new window
instance yields a full response. A limit change in coverage or a missing
row in a truncated view also triggers a full response to avoid false
removals. Normal snapshots and `look` leave this history intact. As before,
element actions use the most recently captured tree.

Windows matches controls by role under a matched parent, preferring a unique
AutomationId, then a unique runtime ID. With missing or repeated runtime
IDs, it pairs equal identifiers and names in sibling order. Identical anonymous siblings can be
ambiguous. The root survives title edits. Returned attributes include
integer screen bounds, name, focus, selection, enabled and offscreen flags,
patterns, toggle, expansion, range and available non-password ValuePattern
values. A long value has a 120-character preview and `valTruncated:true`.
Changes beyond the preview are detected using a private digest.
Delta collection batches UI Automation properties per element during tree
navigation. Each request reads a fresh tree. The previous tree is used only
for matching and comparison.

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
