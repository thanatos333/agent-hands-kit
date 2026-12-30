using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>
/// v1.7: one source of truth for what the agent can do (design/ai-onboarding.md 4.1, 4.6).
/// `desktop-agent capabilities` prints this offline; the command and error tables in the README and AGENTS.md are
/// generated from it (`capabilities --markdown commands|errors`, checked by check-docs.ps1), so docs cannot drift
/// from the code. Errors carry a `next` from here when the throwing site gives none.
/// </summary>
internal static class Capabilities
{
    internal sealed record Err(string Code, string Meaning, string Next, string Since);
    internal sealed record Cmd(string Name, string Usage, string UseWhen, string Gates, string Errors, string Since, string Tags);

    // ------------------------------------------------------------ error catalogue
    public static readonly Err[] Errors =
    {
        new("WINDOW_NOT_FOREGROUND", "`--hwnd` target was not in front; nothing was sent. `detail.foreground` says what was.", "focus <hwnd> --strict, then retry the same command (to close a window: close <hwnd>)", "1.4"),
        new("FOCUS_FAILED", "`focus --strict` could not bring the window to the front.", "screenshot to see why (dialog? UAC? another app holding focus?); send no input meanwhile", "1.4"),
        new("WINDOW_NOT_FOUND", "The window selector matched no window.", "windows --process <name>, then use the numeric hwnd", "1.4"),
        new("WINDOW_AMBIGUOUS", "The window selector matched several windows.", "windows --title <text>, then use the numeric hwnd", "1.4"),
        new("WINDOW_MISMATCH", "`close --expect-process/--expect-title` did not match; nothing closed.", "windows (the hwnd may have been reused), then close the right one", "1.4"),
        new("CLOSE_BLOCKED", "The window is still open after the timeout; `detail.dialogs` lists the app's open dialogs.", "decide the dialog explicitly (never discard the user's work unasked), then close again", "1.4"),
        new("CLOSE_FAILED", "The close request could not be delivered (an elevated window refuses a non-elevated sender).", "status (elevated?); ask the user", "1.4"),
        new("DESKTOP_LEASED", "Another owner holds the desktop lease (`detail.holder`, `secondsLeft`).", "lease status; wait and retry, or use the same --owner on all your calls", "1.4"),
        new("PASTE_READBACK_UNREADABLE", "The clipboard could not be read back (another program kept it open). Nothing was pressed.", "paste --fallback type <text>", "1.4"),
        new("PASTE_CLIPBOARD_OVERWRITTEN", "Another program replaced the clipboard after the write. Nothing was pressed.", "paste --fallback type <text>", "1.4"),
        new("PASTE_READBACK_MISMATCH", "The readback differs from the text. Nothing was pressed.", "paste --fallback type <text>", "1.4"),
        new("PASTE_CLIPBOARD_BUSY", "The clipboard could not be written, or stayed locked so a Ctrl+V would be ignored.", "retry once, then paste --fallback type <text>", "1.4"),
        new("WAIT_TIMEOUT", "`wait-stable`: the region kept changing. `wait-for`: the condition did not hold in time; `detail.observed` says what was seen, `detail.failShot` is a small image.", "read detail.observed; smaller region or longer --timeout", "1.4"),
        new("EXPECT_FAILED", "A `sequence` step's expect check did not hold; steps after it did not run.", "read error and failShot, fix the cause, rerun from failedAt", "1.5"),
        new("PRECOND_FAILED", "A `sequence` step's precondition did not hold; the step did not run.", "read error and failShot, fix the cause, rerun from failedAt", "1.5"),
        new("CHECKPOINT_FAILED", "A `sequence` checkpoint did not hold.", "read error and failShot, fix the cause, rerun from failedAt", "1.5"),
        new("SETTLE_TIMEOUT", "A `sequence` step's settle wait ran out (the screen kept changing).", "longer settle, or a smaller region to settle on", "1.5"),
        new("STEP_FAILED", "A `sequence` step threw an error.", "read error; rerun from failedAt", "1.5"),
        new("BAD_ARGUMENT", "An option value is missing or invalid.", "capabilities --command <name> (usage), or desktop-agent help", "1.6"),
        new("REF_UNKNOWN", "No ref with that name exists in this server session. Refs are memory-only: they die with the server, and names are never reused.", "store it again: links --refs for a page link, ref-put for a value", "dev"),
        new("REF_EXPIRED", "The ref existed but its TTL has passed. An expired ref is never silently re-bound to another target.", "store it again: links --refs for a page link, ref-put for a value (a longer --ttl if the work needs it)", "dev"),
        new("REF_KIND", "The ref holds a different kind of target than the operation needs (link vs value).", "ref-list shows each ref's kind; store the right kind", "dev"),
        new("REF_WINDOW_GONE", "`open-ref`: the window the link ref was captured from no longer exists; nothing was clicked.", "re-run links --refs in the current window", "dev"),
        new("REF_TARGET_GONE", "`open-ref`: no element in the window still points at the ref's URL (the list changed); nothing was clicked.", "re-run links --refs and pick the target again", "dev"),
        new("REF_AMBIGUOUS", "`open-ref`: several elements match the ref's URL and text; refusing to guess, nothing was clicked.", "re-run links and click the element id directly", "dev"),
        new("DUPLICATE_OPERATION", "An action with this operationId already has a journal entry showing it may have taken effect (ok / pass / fail / unknown); it was NOT executed again.", "journal --operation <id> shows the recorded result; use a new operationId only for a genuinely new operation", "dev"),
        new("TXN_PRECONDITION_FAILED", "`transaction`: a precondition definitively does not hold; the operation was NOT executed. `detail.preconditions` says which check failed and why.", "fix the state (or the checks), then resend with the SAME operationId — nothing ran, so the retry cannot duplicate", "dev"),
        new("TXN_PRECONDITION_UNKNOWN", "`transaction`: a precondition could not be observed well enough to judge (incomplete scan, loading, missing source); the operation was NOT executed.", "observe the target read-only (snapshot / verify), restore observability, then resend with the SAME operationId", "dev"),
        new("DETECTOR_NOT_FOUND", "No detector with that id.", "detector list", "1.6"),
        new("DETECTOR_UNCALIBRATED", "The detector has no threshold yet (not calibrated, or calibration failed).", "detector status <id> (says which samples are missing), then detector calibrate <id>", "1.6"),
        new("DETECTOR_NO_FIRE_RIGHTS", "The watch would press or release keys, but its detector failed calibration. `detail.calibration` has the scores and the reason.", "fix the detector (tighter rect, key color, look-alike negatives) and calibrate again; never lower the margin to force it", "1.6"),
        new("DETECTOR_NOT_ARMED", "The detector passed calibration on samples but has not passed a live shadow trial; an acting watch is refused.", "watch '[{\"det\":\"<id>\",\"shadow\":true}]' --add, do the task, detector review <id>; or \"allowCalibrated\":true in the watch (your risk)", "1.7"),
        new("DETECTOR_STALE", "The environment changed since calibration (window size, monitors/DPI, app version); `detail.changed` lists what.", "detector sample <id> pos and neg now (1+ each), then detector verify <id>", "1.7"),
        new("MEANING_REQUIRED", "`detector add` needs --meaning (what a fire means); --not-meaning is strongly recommended.", "detector add <id> ... --meaning \"...\" --not-meaning \"...\"", "1.7"),
        new("ANCHOR_NOT_FOUND", "No visible, non-minimized window matches the anchor (process name, title part or hwnd).", "windows; use the process name of the target; restore it if minimized", "1.7"),
        new("RECT_OUTSIDE_ANCHOR", "With --anchor, rects are client-relative and must lie inside the window's client area.", "windows shows \"client\" [x,y,w,h]; subtract its x,y from screen coordinates", "1.7"),
        new("RECT_OUTSIDE_IMAGE", "`detector sample --file`: the detector rect is not inside the image.", "pass --origin x,y (where the image's top-left is), or sample live without --file", "1.7"),
        new("VERIFY_NEEDS_SAMPLES", "`detector verify` needs at least one positive and one negative sample taken in the current environment.", "detector sample <id> pos / neg now, then detector verify <id>", "1.7"),
        new("RECIPE_NOT_FOUND", "No recipe with that name.", "capabilities (lists recipes)", "1.7"),
        new("RECIPE_NO_DETECTOR", "This recipe's advice is to not build a pixel detector (a window or a region change is better observed another way).", "read detail.advice and detail.steps", "1.7"),
        new("RECORDING_NOT_FOUND", "No recording with that name.", "detector record <name> --rect ... --for 60 (or list: detector recordings)", "1.7"),
        new("GOAL_BUSY", "`goal-run` is exclusive: a goal run, an acting watch, a running plan or a competing desktop operation is active.", "goal-status / watch-status show what is active; wait for it to end or stop it first", "dev"),
        new("GOAL_TIMEOUT", "`goal-run`: the trigger detector did not fire before the deadline; nothing was sent.", "goal-status shows the saved result; check the trigger detector and the deadline", "dev"),
        new("GOAL_ABORTED", "`goal-run`: the run was aborted (stop condition, guard loss, cancel, or a refused send). `detail.reason` says which.", "goal-status shows the saved result; fix the cause in detail.reason first", "dev"),
        new("GOAL_UNCONFIRMED", "`goal-run`: the key was sent once, but the success detector did not observe success within withinMs.", "goal-status shows the saved result; check the success detector and detail.missing", "dev"),
        new("GOAL_NOT_FOUND", "`goal-status` / `goal-cancel`: no run with that id for that owner in this boot.", "check --id and --owner; results live for one boot only (status shows data.instanceId)", "dev"),
        new("GOAL_EXPIRED", "`goal-status` / `goal-cancel`: the run result was evicted (only the last 256 results are kept per boot).", "the run is over; start a new run with a new runId if needed", "dev"),
        new("GOAL_CAPACITY", "`goal-run`: the per-boot result and tombstone stores are full; new runs are refused.", "restart the server to reset the run table", "dev"),
        new("GOAL_ID_CONFLICT", "`goal-run`: the runId was already used in this boot with a different request.", "use a new runId, or resend the identical request to attach to the saved result", "dev"),
        new("GOAL_INSTANCE_CHANGED", "The instanceId belongs to a different server boot (the server restarted since it was issued).", "status (read the new data.instanceId) and start a new run; old runs are never re-issued", "dev"),
        new("GOAL_CLEANUP_FAILED", "`goal-run`: cleanup could not prove the run's keys were released and its registrations removed; the outcome is not counted as success.", "release-all, then check watch-status (goal section) and held keys before any new input", "dev"),
        new("NOTHING_TO_REVIEW", "The detector has no shadow fires.", "watch '[{\"det\":\"<id>\",\"shadow\":true}]' --add, then do the task", "1.7"),
        new("IMPORT_CONFLICT", "A detector with that id exists already.", "detector import <zip> --as <new id> (or --replace)", "1.7"),
        new("SERVER_UNREACHABLE", "The client could not reach the server (not running, other port, other user).", "status; start the server (desktop-agent serve, usually a scheduled task); check DESKTOP_AGENT_PORT", "1.7"),
    };

    /// <summary>Watch fires that may not act are recorded with one of these in `blocked`.</summary>
    public static readonly (string Code, string Meaning)[] Blocked =
    {
        ("DETECTOR_NO_FIRE_RIGHTS", "calibration failed meanwhile"),
        ("DETECTOR_NOT_ARMED", "the detector lost its armed state (recalibrated) and the watch has no allowCalibrated"),
        ("AGENT_STOPPED", "STOP file present"),
        ("DESKTOP_LEASED:<holder>", "another owner holds the lease"),
        ("DESKTOP_LOCKED", "the desktop is locked or on the secure desktop"),
    };

    /// <summary>Warning codes that responses may carry in `warnings[]` (each with message and next).</summary>
    public static readonly (string Code, string Meaning)[] WarningCodes =
    {
        ("UNANCHORED", "absolute screen rect: breaks when the window moves"),
        ("NO_NOT_MEANING", "the detector does not say what a fire does not prove"),
        ("MARGIN_WEAK", "calibration margin below twice the minimum"),
        ("NO_HARD_NEGATIVES", "every negative is easy: look-alikes were not sampled"),
        ("JPEG_SAMPLE", "a sample came from a JPEG file (lossy: scores shift)"),
        ("JPEG_SAMPLES", "calibration used JPEG samples"),
        ("MIXED_ENVIRONMENT", "samples from a different screen/window environment"),
        ("REARM_NEEDED", "recalibration reset the shadow trial"),
        ("ARMED_WITHOUT_SHADOW", "armed by a human without a live trial"),
        ("ACTING_ON_CALIBRATED", "an acting watch on a detector without a shadow trial (allowCalibrated)"),
        ("NO_EXPECT", "an acting watch without an expected outcome"),
        ("NO_SETTLE", "an acting watch presses without settling first"),
        ("OUTCOMES_UNCONFIRMED", "many fires did not lead to the expected result"),
        ("EXPECT_PROVISIONAL", "outcomes use a provisional minScore (the success detector is not calibrated yet)"),
        ("SAMPLE_LOOKS_POSITIVE", "a negative sample scores like a positive (the thing may still be on screen)"),
        ("SAMPLE_LOOKS_NEGATIVE", "a positive sample scores below the threshold"),
    };

    public static Err? Error(string code) => Errors.FirstOrDefault(e => e.Code == code);

    // ------------------------------------------------------------ commands
    private const string Lease = "lease", Hwnd = "hwnd", None = "-";

    public static readonly Cmd[] Commands =
    {
        new("version", "version", "check client version and paths (works offline)", None, "", "1.0", "install check doctor"),
        new("capabilities", "capabilities [--task \"words\"] [--command name] [--code CODE] [--markdown commands|errors]", "find the commands and recipes for a task; look up an error code (works offline)", None, "", "1.7", "help discover what can how"),
        new("suggest-key", "suggest-key \"phrase\"", "suggest a Japanese or English shortcut offline without sending input", None, "BAD_ARGUMENT", "dev", "offline shortcut suggestion"),
        new("status", "status", "server version, elevation, lock state, paths", None, "SERVER_UNREACHABLE", "1.0", "health locked elevated"),
        new("idle", "idle", "seconds since the user's last real input (is a human at this PC right now?)", None, "", "1.0", "idle human present away last input"),
        new("monitors", "monitors", "screen layout and DPI", None, "", "1.0", "screen dpi layout"),
        new("windows", "windows [--process name] [--title text]", "list windows with hwnd, process, window rect and client rect", None, "", "1.0", "window hwnd find list client"),
        new("look", "look [--window w] [--rect x,y,w,h] [--ocr [--lang ja]]", "text-first observation of what is on screen, before any screenshot", None, "", "1.5", "observe see read screen text"),
        new("screenshot", "screenshot [--window w | --client w | --rect x,y,w,h] [--out p] [--format png|jpg] [--scale s] [--changed] [--inline [--save]] [--image-out p] [--backend gdi|dxgi-guarded [--after-change] [--dxgi-wait-ms n]]", "look at pixels; --changed returns only what changed; --inline returns the image as Base64 (1.7.1). --backend dxgi-guarded (opt-in; default gdi): use the GPU duplication frame only when it is a new dirty frame whose present time advanced, not black, differs from the last image when --after-change, and matches an independent GDI read of 8 rows and 8 columns; otherwise GDI is used. captureInfo.route says dxgi or gdi-fallback and reason says why", None, "", "1.0", "image picture observe changed inline base64 remote"),
        new("snapshot", "snapshot [window] [--depth n] [--max n] [--region x,y,w,h] [--diff] [--query \"words\"] [--role Type[,Type]] [--limit n] [--skip-unchanged] [--if-hash H] [--delta SESSION [--since REV] [--wait-change MS] [--changes] [--mirror]] [--baseline SESSION]", "UIA controls with clickable IDs. To FIND something use --query (every word must occur in name/automationId/value, case-insensitive) and/or --role: only the matches come back (default 20, --limit up to 300), flat, ids still clickable -- far smaller than the whole tree. To POLL a window use --skip-unchanged: an answer identical to the last one for the same window and arguments becomes {unchanged:true, hash} (--if-hash H compares with your own earlier hash instead). Use --delta for session changes or --baseline to reset; add --changes for the compact operation list (v2: add with new:true / set with only the changed fields / del), --mirror to read the server's copy of the session tree without walking UIA.", None, "", "1.0", "ui controls elements buttons uia changes delta find search query poll unchanged"),
        new("links", "links [window] [--max n] [--contains text] [--refs [--ttl ms]]", "list the window's hyperlinks with their URLs and element ids (l1, l2, ...) in ONE call; the server walks as deep as the links sit, so no --depth is needed. To open an item in a web page or any dense list of links: run links, then click <id> — the click runs the element itself (Invoke), no screenshot coordinates, so shifting rows cannot make it miss. Prefer this over coordinate clicks whenever the target is a link; verify the landing with snapshot (the new page's Document name and the item's own id must both match).", None, "", "dev", "links hyperlinks url open list web navigate element invoke dense rows"),
        new("verify", "verify --file checks.json [--window w] [--detail L0|L1|L2|L3] [--timeout ms]", "verify a landing or a form state server-side in ONE call instead of reading a snapshot: checks (1-16, each with id+kind) cover element-value, element-state, document-name, document-url, link-target, related-elements (author+body inside the SAME container), count, appeared-since (baseline = an earlier verify evidenceId), persisted (optional reload element to Invoke first), file-result and no-error. Verdicts are three-valued (pass/fail/unknown): absence-based verdicts are only definite on a complete scan with no loading indicator, otherwise unknown -- never treat unknown as success. L0 returns only verdict+per-check verdicts+evidenceId; a non-pass verdict auto-includes L1 details, --detail L2/L3 adds matched-element context/tree. --timeout re-evaluates every 250 ms until all checks pass. A check may carry \"ref\" instead of its expected value (document-url/link-target take a link ref; element-value/related-elements/file-result take a value ref) so the expected URL, id or body never has to be re-typed. Optional \"ctx\" {proc, step, trial, env, terminal} labels the call in the journal so recovery can be analysed per procedure step.", None, "BAD_ARGUMENT REF_UNKNOWN REF_EXPIRED REF_KIND", "dev", "verify check confirm landing value state document url count persisted evidence staged"),
        new("open-ref", "open-ref <ref>", "open a link stored earlier by links --refs: the server re-resolves the element by its stored URL inside the same window and Invokes it — by identity, never by position, so list re-renders and row shifts cannot redirect it. Refs survive later links/snapshot calls (element ids do not). A target that vanished, a window that closed or a match that became ambiguous fails with a REF_* error and clicks nothing.", Lease, "REF_UNKNOWN REF_EXPIRED REF_KIND REF_WINDOW_GONE REF_TARGET_GONE REF_AMBIGUOUS DESKTOP_LEASED", "dev", "ref open link stored durable navigate"),
        new("ref-put", "ref-put --file f | --value text [--name n] [--label l] [--kind value|url|file] [--ttl ms]", "store a long value (a draft body, a URL, a file path) server-side under a short ref so it never has to be re-typed or re-read: paste --ref enters it, verify checks can compare against it via \"ref\", ref-get reads it back. Names are never reused; the default TTL is 30 minutes.", None, "BAD_ARGUMENT", "dev", "ref store value draft url path hold"),
        new("ref-list", "ref-list [--all]", "list the stored refs (name, kind, label, target id, expiry) WITHOUT their payload values, so choosing a ref costs a few tokens. --all also shows expired ones.", None, "", "dev", "ref list stored names"),
        new("ref-get", "ref-get <ref>", "read back one stored ref's payload (a link's URL or a value's text) for the rare case it is genuinely needed outside the server.", None, "REF_UNKNOWN REF_EXPIRED", "dev", "ref get read back url value"),
        new("journal", "journal [--since seq] [--for-action a] [--operation id] [--limit n] [--recovery]", "the server's own structured record of operations and their results (ok / pass / fail / unknown / error, with the error code) — check what already ran before resuming or retrying. Entries carry phase (pre / maybe-sent / confirmed), the server-measured elapsedMs, and the caller's ctx labels (proc / step / trial / env) when sent. With \"recovery\": true the journal instead returns recovery episodes: every failed procedure step classified by what the journal itself shows made it recover (time-only / research-same-target / env-change / unresolved / unclassified). Actions sent with an operationId are refused as DUPLICATE_OPERATION once a prior entry shows they may have taken effect; payloads (typed text, stored values) are never recorded, only labels and lengths.", None, "BAD_ARGUMENT", "dev", "journal record history operation resume duplicate idempotent"),
        new("transaction", "transaction --file txn.json [--window w]", "run ONE effectful operation as a verified contract, in one call: preconditions (verify checks) are confirmed first — if they fail or cannot be observed, NOTHING runs (TXN_PRECONDITION_*, and the same operationId may be corrected and resent); then a write-ahead journal entry is written and the operation executes exactly once; then postconditions (verify checks) arbitrate the outcome: confirmed / postcondition-failed / outcome-unknown. outcome-unknown is never retried automatically — read the journal and the real state, then decide. operationId is required and journal-guarded across restarts and crashes. The operation is any single action body (click / paste / step / open-ref / setvalue ...); meta and async actions (journal, goal-run, program, transaction itself) are refused. txn.json: {operationId, window?, targetRef?, preconditions?, preTimeoutMs?, operation, postconditions?, postTimeoutMs?, receipt?: compact|full}.", Lease, "BAD_ARGUMENT TXN_PRECONDITION_FAILED TXN_PRECONDITION_UNKNOWN DUPLICATE_OPERATION REF_UNKNOWN REF_EXPIRED REF_KIND DESKTOP_LEASED WINDOW_NOT_FOREGROUND WINDOW_NOT_FOUND WINDOW_AMBIGUOUS", "dev", "transaction contract verified execute once idempotent submit save send receipt outcome unknown precondition postcondition"),
        new("pixel", "pixel x y", "color of one screen point", None, "", "1.0", "color check"),
        new("histogram", "histogram [--rect x,y,w,h | --window w] [--top n]", "dominant colors of a region (state check, key color for a detector)", None, "", "1.4", "color region dominant"),
        new("find-image", "find-image --file t.png [--region r | --window w] [--threshold 0.85] [--scales 1,1.25,1.5]", "locate an element by its picture (one-off; for repeated fast checks use a detector)", None, "", "1.0", "image locate template"),
        new("find-text", "find-text <text> [--region r | --window w] [--lang ja-JP]", "locate visible text by OCR", None, "", "1.0", "ocr text locate"),
        new("wait-stable", "wait-stable [--rect r | --window w] [--stable ms] [--timeout ms]", "wait until a region stops changing (instead of sleeps)", None, "WAIT_TIMEOUT", "1.4", "wait stable animation settle"),
        new("wait-for", "wait-for --window-exists t | --window-gone t | --fg-title t | --text t | --pixel x,y,#RRGGBB | --any json [--stable-ms n] | --wait-policy signal [--stable-ms n] [--timeout ms]", "wait for a condition or the first matching alternative; waitPolicy=signal (SPEC-3, wait.signal.v1) wakes on WinEvent/UIA notifications with the 150ms periodic check kept as fallback, per-step via waitPolicy on sequence/step precond/expect", None, "WAIT_TIMEOUT", "1.5", "wait condition dialog appear window alternatives signal event"),
        new("focus", "focus <hwnd|title> [--strict]", "bring a window to the front", Lease, "FOCUS_FAILED WINDOW_NOT_FOUND WINDOW_AMBIGUOUS", "1.0", "window front activate"),
        new("close", "close <hwnd|title> [--expect-process p] [--expect-title t]", "close a window safely (no keyboard, no focus needed)", Lease, "CLOSE_BLOCKED CLOSE_FAILED WINDOW_MISMATCH", "1.4", "close window quit"),
        new("click", "click <elementId> | click --xy x,y | click --anchor w --rel dx,dy [--button b] [--count n]", "click a control or a point", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "click mouse press button"),
        new("type", "type <text>", "type Unicode text", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "type text input"),
        new("paste", "paste <text> | paste --file f | paste --ref r [--verify strict|lenient] [--fallback type]", "enter long text through the verified clipboard; --ref pastes a value stored by ref-put (or a link ref's URL) so the text itself never travels again", Lease + " " + Hwnd, "PASTE_READBACK_UNREADABLE PASTE_CLIPBOARD_OVERWRITTEN PASTE_READBACK_MISMATCH PASTE_CLIPBOARD_BUSY", "1.4", "paste text clipboard"),
        new("setvalue", "setvalue <elementId> <text>", "write a field's value directly through UIA (the most reliable entry of all when the element exists)", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "set value field uia direct write"),
        new("scrollintoview", "scrollintoview <elementId>", "scroll an element into view through UIA", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "scroll into view element uia reveal"),
        new("clipboard", "clipboard get | clipboard set <text>", "read or write the clipboard itself (same session only; another session's clipboard does not reach the user's apps)", None, "", "1.0", "clipboard read write copy"),
        new("key", "key <chord>", "press a key or chord (ctrl+s)", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "key shortcut press"),
        new("hold", "hold <key> <ms>", "hold a key for an exact time (blocks until done)", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND", "1.0", "key hold game move"),
        new("keydown", "keydown <key>", "press a key down and keep it down (pair with keyup; in a step, a hold is a keydown whose keyup carries the delay)", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "key down press hold modifier separate"),
        new("keyup", "keyup <key>", "release a key held down by keydown", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "key up release separate"),
        new("move", "move x y | move dx dy --rel [--steps n] [--interval-ms ms]", "move the cursor to a screen point; --rel sends a raw relative delta (game camera look, works with a hidden cursor); --steps n (1.7.1) splits it into n parts sent --interval-ms apart (default 10; n<=1000, total<=10 s) for smooth, even turns", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED BAD_ARGUMENT", "1.0", "mouse cursor relative camera look turn view game smooth steps"),
        new("drag", "drag x1 y1 x2 y2 [--button b]", "drag the pointer from one point to another (in a step, drag also takes a duration in ms)", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "drag mouse slide press move"),
        new("scroll", "scroll x y [--delta n] [--horizontal]", "wheel-scroll at a point; in a step the form is {\"do\":\"scroll\",\"dx\":n,\"dy\":n,\"x\":n,\"y\":n} and the x/y are required there", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "scroll wheel"),
        new("path", "path x,y [x,y,pressure ...] [--duration ms] [--profile p] [--peak n] [--pressure n]", "a timed interpolated move through points over --duration ms (default 500); with pressure options the same path draws as a pen stroke", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED BAD_ARGUMENT", "1.0", "path points interpolated move timed stroke"),
        new("raw", "raw '<json events>' | raw --file f.json", "low-level SendInput events when no command fits, e.g. holding a mouse button: {\"kind\":\"mouse\",\"flags\":f,\"dx\":n,\"dy\":n,\"data\":n} with MOUSEEVENTF bits (1 move relative, 2/4 left down/up, 8/16 right down/up, 0x800 wheel by data, 0x8000 absolute: pixel \"x\"/\"y\" are converted); {\"kind\":\"key\",\"vk\":n|\"scan\":n,\"flags\":n,\"down\":true|false}", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.0", "raw sendinput low-level mouse button down up press hold wheel events"),
        new("mouse-stream", "mouse-stream dx dy [--step n] [--interval-ms ms] [--button none|left|right|middle] [--pre-ms ms] [--post-ms ms] [--no-coalesce]", "1.7.2: press a button (optional), stream relative mouse deltas of at most --step counts (default 4) every --interval-ms (default 8), release the button, all in one action (sequence/step can use it as {\"do\":\"mouse-stream\",\"dx\":n,\"dy\":n,...}); for apps that read the mouse's movement itself (raw input / DirectInput, e.g. an orbit camera dragged with a held button) where move/drag do nothing. --pre-ms/--post-ms (default 50) hold the button before/after the motion; <=5000 events, <=15 s", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED BAD_ARGUMENT", "1.7.2", "mouse relative raw delta stream drag orbit camera button hold rotate game directinput"),
        new("pen-down", "pen-down x y [--pressure n]", "touch the virtual pen down at a point (pressure 0-1024; pen and mouse are exclusive, a second pen-down is an error)", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.4", "pen down draw pressure tablet touch"),
        new("pen-move", "pen-move x y [--pressure n]", "move the touching pen to a point", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.4", "pen move draw pressure"),
        new("pen-up", "pen-up", "lift the virtual pen", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED", "1.4", "pen up release lift"),
        new("pen-stroke", "pen-stroke x,y [x,y,pressure ...] [--duration ms] [--profile taper|taper-in|taper-out|constant] [--peak n] [--pressure n]", "draw a whole pen stroke through points in one call (the reliable way; per-point pressure wins over the profile preset)", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND DESKTOP_LEASED BAD_ARGUMENT", "1.4", "pen stroke draw path pressure taper"),
        new("program", "program --file graph.json [--dry-run] [--hwnd n --owner name]", "bounded state machine with guarded inputs and timeout recovery", Lease + " " + Hwnd, "BAD_ARGUMENT WINDOW_MISMATCH", "1.8", "local loop feedback interrupt recover"),
        new("sequence", "sequence <json> | sequence --file f [--dry-run] [--quiet] [--inline]", "timed steps with checks and local choose branches; a failed check fails the request itself (ok:false with the code, the full report and any failedCondition trace in detail)", Lease + " " + Hwnd, "EXPECT_FAILED PRECOND_FAILED CHECKPOINT_FAILED SETTLE_TIMEOUT STEP_FAILED WAIT_TIMEOUT", "1.0", "batch steps script timed choose alternatives branch"),
        new("step", "step ['<json steps>' | --file f] [--client w | --window w | --rect x,y,w,h] [--settle-ms n | --stable ms --timeout ms | --no-settle] [--scale s] [--image-out p]", "act, settle, capture in ONE request: the low-latency loop for remote/game control (inline JPEG)", Lease + " " + Hwnd, "BAD_ARGUMENT EXPECT_FAILED PRECOND_FAILED STEP_FAILED", "1.7.1", "loop act observe latency remote game screenshot inline one round trip"),
        new("plan", "plan '<json steps>' [--cancel]", "asynchronous timed keys (returns at once); a newer plan or a firing watch supersedes it", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND BAD_ARGUMENT", "1.6", "move keys async game chunk walk"),
        new("guarded-plan", "guarded-plan '<json steps>' --hwnd n [--takeover-px 12]", "timed keys with pointer takeover and continued guard checks", Lease + " " + Hwnd, "WINDOW_NOT_FOREGROUND BAD_ARGUMENT", "dev", "move keys async game takeover"),
        new("release-all", "release-all [--clear-watches]", "release every key a plan holds (and disarm watches)", Lease, "", "1.6", "stop release keys"),
        new("watch", "watch '<json array>' | watch --file f [--add] [--interval ms] | watch clear", "react in milliseconds when a detector fires: press keys, shadow-trial a detector, check an expected outcome (\"expect\":{\"det\":d,\"withinMs\":2000,\"minScore\":0.5 if d is not calibrated yet}); \"edge\":true fires once per appearance (default for shadow)", Lease, "DETECTOR_NOT_FOUND DETECTOR_UNCALIBRATED DETECTOR_NO_FIRE_RIGHTS DETECTOR_NOT_ARMED DETECTOR_STALE", "1.6", "react reflex fast prompt game timing press when appears"),
        new("watch-status", "watch-status", "armed watches, best score so far, tick cost", None, "", "1.6", "watch status"),
        new("goal", "goal run --file <json> | goal status --id <runId> | goal cancel --id <runId> [--owner o] [--instance id]", "SPEC-1: one request that registers detectors, waits for the trigger, sends the recipe's single key once, confirms on a different detector and cleans up (v1: gym-enter-v1, reflex-gym Enter); exclusive reservation; a disconnect does not cancel it, goal-status re-attaches within the deadline", Lease, "BAD_ARGUMENT GOAL_BUSY GOAL_TIMEOUT GOAL_ABORTED GOAL_UNCONFIRMED GOAL_NOT_FOUND GOAL_EXPIRED GOAL_CAPACITY GOAL_ID_CONFLICT GOAL_INSTANCE_CHANGED GOAL_CLEANUP_FAILED DETECTOR_UNCALIBRATED DETECTOR_NO_FIRE_RIGHTS DETECTOR_NOT_ARMED DETECTOR_STALE", "dev", "goal run once enter confirm wait trigger success one request"),
        new("events", "events [--since n] [--limit n] [--wait-ms n]", "read a page of watch events or wait for new ones", None, "", "1.6", "events fires outcomes log cursor wait"),
        new("detector add", "detector add <id> --meaning \"...\" [--not-meaning \"...\"] [--anchor process] --rect x,y,w,h [--recipe r] [--kind template|color] [--template-rect r] [--key-color #RRGGBB] [--color #RRGGBB]", "define a screen test (rect client-relative with --anchor)", None, "MEANING_REQUIRED ANCHOR_NOT_FOUND RECT_OUTSIDE_ANCHOR RECIPE_NOT_FOUND RECIPE_NO_DETECTOR BAD_ARGUMENT", "1.6", "detector define prompt react"),
        new("detector sample", "detector sample <id> pos|neg [--file png --origin x,y] [--undo]", "store a labelled sample (live capture by default); --undo moves the newest one aside", None, "DETECTOR_NOT_FOUND ANCHOR_NOT_FOUND RECT_OUTSIDE_IMAGE", "1.6", "sample label"),
        new("detector calibrate", "detector calibrate <id> [--min-margin m] [--min-samples n]", "set the threshold; checks the margin and a held-out third of the samples", None, "DETECTOR_NOT_FOUND", "1.6", "calibrate threshold"),
        new("detector probe", "detector probe [id ...]", "score detectors on the live screen now", None, "ANCHOR_NOT_FOUND", "1.6", "probe score test"),
        new("detector list", "detector list", "one line per detector: state, meaning, margin, next", None, "", "1.6", "list registry"),
        new("detector show", "detector show <id>", "one detector's full card: state and why, meaning, anchor, calibration, shadow, outcomes, next", None, "DETECTOR_NOT_FOUND", "1.7", "show card registry"),
        new("detector status", "detector status <id>", "where the detector is in the build flow and the next command", None, "DETECTOR_NOT_FOUND", "1.7", "status flow next"),
        new("detector verify", "detector verify <id>", "re-check a stale detector with samples from the current environment", None, "VERIFY_NEEDS_SAMPLES", "1.7", "stale verify moved resized"),
        new("detector review", "detector review <id> [--mark seq=real|false,...]", "label shadow-trial fires; zero false fires (and 2+ real) -> armed; marked fires become samples", None, "NOTHING_TO_REVIEW", "1.7", "shadow review arm label"),
        new("detector arm", "detector arm <id> --force --reason \"...\"", "a human decision to arm without a shadow trial (recorded)", None, "DETECTOR_UNCALIBRATED", "1.7", "arm force"),
        new("detector record", "detector record <name> (--det id | [--anchor p] --rect x,y,w,h) [--every ms] [--for s]", "record frames of a region during real work: is the thing visible at all, and how often?", None, "ANCHOR_NOT_FOUND", "1.7", "record frames feasibility collect"),
        new("detector recordings", "detector recordings", "list recordings", None, "", "1.7", "recordings list"),
        new("detector suggest", "detector suggest --from png [--point x,y] [--origin x,y] [--anchor p]", "propose rect, template rect and key color from one positive frame", None, "ANCHOR_NOT_FOUND", "1.7", "suggest template crop color"),
        new("detector label", "detector label <recording> --det id [--apply]", "score a recording with a draft detector, contact sheet + labels.json (hardest first); --apply imports the labels as samples", None, "RECORDING_NOT_FOUND DETECTOR_NOT_FOUND", "1.7", "label contact sheet samples"),
        new("detector report", "detector report", "a self-contained HTML page of the registry for humans (in the shots folder)", None, "", "1.7", "report html human"),
        new("detector export", "detector export <id> --out f.zip", "pack a detector (definition, template, samples, calibration) for another PC; rights never travel", None, "DETECTOR_NOT_FOUND", "1.7", "export share"),
        new("detector import", "detector import <f.zip> [--as id] [--replace]", "unpack a detector; it arrives sampled and must calibrate and shadow-trial here", None, "IMPORT_CONFLICT", "1.7", "import share"),
        new("detector remove", "detector remove <id>", "forget a detector (its folder stays)", None, "DETECTOR_NOT_FOUND", "1.6", "remove delete"),
        new("lease", "lease acquire [--ttl s] | lease release [--force] | lease status", "hold the desktop exclusively for a while", None, "", "1.3", "lease exclusive"),
        new("launch", "launch <app> [--args \"...\"] (or --args=\"--x y\")", "start a program", Lease, "", "1.0", "start run program"),
        new("stop-server", "stop-server", "stop the resident server", None, "", "1.0", "stop server"),
    };

    // ------------------------------------------------------------ queries
    public static JsonObject All()
    {
        var o = new JsonObject
        {
            ["version"] = Program.Version,
            ["gates"] = new JsonObject
            {
                ["lease"] = "input is refused while another --owner holds the desktop lease (DESKTOP_LEASED)",
                ["hwnd"] = "with --hwnd <n>, input is refused unless that window is in front (WINDOW_NOT_FOREGROUND)",
                ["elevation"] = "input to an elevated window needs an elevated server (status.elevated)",
                ["stop"] = "a STOP file refuses everything but status",
            },
            ["commands"] = new JsonArray(Commands.Select(CmdJson).ToArray()),
            ["errors"] = new JsonArray(Errors.Select(ErrJson).ToArray()),
            ["warnings"] = new JsonArray(WarningCodes.Select(w => (JsonNode)new JsonObject { ["code"] = w.Code, ["meaning"] = w.Meaning }).ToArray()),
            ["blocked"] = new JsonArray(Blocked.Select(w => (JsonNode)new JsonObject { ["code"] = w.Code, ["meaning"] = w.Meaning }).ToArray()),
            ["recipes"] = new JsonArray(Recipes.All().Select(r => (JsonNode)new JsonObject { ["id"] = r["id"]?.DeepClone(), ["useWhen"] = r["useWhen"]?.DeepClone() }).ToArray()),
            ["next"] = "capabilities --task \"<what you want to do>\" narrows this to what is relevant",
        };
        return o;
    }

    private static JsonNode CmdJson(Cmd c) => new JsonObject
    {
        ["name"] = c.Name, ["usage"] = c.Usage, ["useWhen"] = c.UseWhen, ["gates"] = c.Gates == None ? "" : c.Gates,
        ["errors"] = c.Errors, ["since"] = c.Since,
    };

    private static JsonNode ErrJson(Err e) => new JsonObject { ["code"] = e.Code, ["meaning"] = e.Meaning, ["next"] = e.Next, ["since"] = e.Since };

    /// <summary>Keyword match (no model): words against tags, names and use-when text of commands and recipes.</summary>
    public static JsonObject ForTask(string task)
    {
        var words = task.ToLowerInvariant().Split(new[] { ' ', ',', '.', '/', '-', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries)
                        .Where(w => w.Length > 2 && !Stop.Contains(w)).Distinct().ToList();
        int ScoreText(string tags, string text)
        {
            int s = 0;
            var tagSet = tags.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string t = text.ToLowerInvariant();
            foreach (var w in words)
            {
                if (tagSet.Any(tg => tg == w || (w.Length > 4 && tg.StartsWith(w[..^1])))) s += 3;
                else if (t.Contains(w)) s += 1;
            }
            return s;
        }
        var recs = Recipes.All()
            .Select(r => (R: r, S: ScoreText(string.Join(' ', (r["tags"] as JsonArray ?? new()).Select(x => x!.GetValue<string>())),
                                          (r["title"] + " " + r["useWhen"]))))
            .Where(x => x.S > 0).OrderByDescending(x => x.S).Take(2).ToList();
        var cmds = Commands.Select(c => (C: c, S: ScoreText(c.Tags + " " + c.Name, c.UseWhen)))
            .Where(x => x.S > 0).OrderByDescending(x => x.S).Take(8).ToList();
        var o = new JsonObject
        {
            ["task"] = task,
            ["recipes"] = new JsonArray(recs.Select(x => x.R.DeepClone()).ToArray()),
            ["commands"] = new JsonArray(cmds.Select(x => CmdJson(x.C)).ToArray()),
        };
        if (recs.Count > 0)
            o["next"] = recs[0].R["kind"]?.GetValue<string>() == "none"
                ? recs[0].R["steps"]?[0]?.GetValue<string>()
                : "follow recipes[0].steps; every detector response also says its next command";
        else o["next"] = cmds.Count > 0 ? $"capabilities --command \"{cmds[0].C.Name}\"" : "capabilities (everything), or rephrase the task";
        o["readFirst"] = "AGENTS.md section 3 (rules), patterns/reflex-watch.md for real-time reactions";
        return o;
    }

    private static readonly HashSet<string> Stop = new() { "the", "and", "for", "with", "that", "this", "when", "into", "from", "want", "need", "how", "make", "use", "using", "able", "get" };

    public static JsonObject ForCommand(string name)
    {
        var c = Commands.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
             ?? Commands.FirstOrDefault(x => x.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
             ?? throw new AgentError("BAD_ARGUMENT", $"no command '{name}'", "capabilities (lists all)");
        var o = (JsonObject)CmdJson(c);
        o["errorDetails"] = new JsonArray(c.Errors.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(Error).Where(e => e != null).Select(e => ErrJson(e!)).ToArray());
        return o;
    }

    public static JsonObject ForCode(string code)
    {
        var e = Error(code.ToUpperInvariant());
        if (e != null) return (JsonObject)ErrJson(e);
        var w = WarningCodes.FirstOrDefault(x => x.Code == code.ToUpperInvariant());
        if (w.Code != null) return new JsonObject { ["code"] = w.Code, ["kind"] = "warning", ["meaning"] = w.Meaning };
        throw new AgentError("BAD_ARGUMENT", $"unknown code '{code}'", "capabilities (lists errors and warnings)");
    }

    // ------------------------------------------------------------ generated docs
    public static string Markdown(string which)
    {
        var sb = new StringBuilder();
        static string Cell(string s) => s.Replace("|", "\\|");
        switch (which)
        {
            case "commands":
                sb.AppendLine("| Command | Use when | Gates | Since |");
                sb.AppendLine("|---|---|---|---|");
                foreach (var c in Commands)
                    sb.AppendLine($"| `{Cell(c.Usage)}` | {Cell(c.UseWhen)} | {(c.Gates == None ? "" : c.Gates)} | {c.Since} |");
                break;
            case "errors":
                sb.AppendLine("| `code` | Meaning | Next | Since |");
                sb.AppendLine("|---|---|---|---|");
                foreach (var e in Errors)
                    sb.AppendLine($"| `{e.Code}` | {Cell(e.Meaning)} | {Cell(e.Next)} | {e.Since} |");
                break;
            case "warnings":
                sb.AppendLine("| Warning `code` | Meaning |");
                sb.AppendLine("|---|---|");
                foreach (var w in WarningCodes) sb.AppendLine($"| `{w.Code}` | {Cell(w.Meaning)} |");
                foreach (var b in Blocked) sb.AppendLine($"| `blocked: {Cell(b.Code)}` | {Cell(b.Meaning)} |");
                break;
            default: throw new AgentError("BAD_ARGUMENT", "--markdown commands|errors|warnings");
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>v1.7 recipes (design 4.7): small JSON files without app-specific pixels, embedded in the exe.</summary>
internal static class Recipes
{
    private static List<JsonObject>? _all;

    public static List<JsonObject> All()
    {
        if (_all != null) return _all;
        var list = new List<JsonObject>();
        var asm = Assembly.GetExecutingAssembly();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.Contains(".recipes.") && n.EndsWith(".json")).OrderBy(n => n))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var r = new StreamReader(s);
            if (JsonNode.Parse(r.ReadToEnd()) is JsonObject o) list.Add(o);
        }
        return _all = list;
    }

    public static JsonObject Get(string id) =>
        All().FirstOrDefault(r => r["id"]?.GetValue<string>() == id)
        ?? throw new AgentError("RECIPE_NOT_FOUND", $"no recipe '{id}'", "capabilities (lists recipes: " + string.Join(", ", All().Select(r => r["id"])) + ")");

    /// <summary>detector add --recipe: fill kind and defaults; values given explicitly win.</summary>
    public static void Apply(JsonObject req)
    {
        if (req["recipe"]?.GetValue<string>() is not string id) return;
        var r = Get(id);
        string kind = r["kind"]?.GetValue<string>() ?? "template";
        if (kind == "none")
            throw new AgentError("RECIPE_NO_DETECTOR", $"recipe '{id}' says: do not build a pixel detector for this", r["steps"]?[0]?.GetValue<string>(),
                new JsonObject { ["advice"] = r["advice"]?.DeepClone(), ["steps"] = r["steps"]?.DeepClone() });
        if (req["kind"] == null) req["kind"] = kind;
        if (r["defaults"] is JsonObject def)
            foreach (var kv in def)
                if (req[kv.Key] == null) req[kv.Key] = kv.Value?.DeepClone();
    }
}
