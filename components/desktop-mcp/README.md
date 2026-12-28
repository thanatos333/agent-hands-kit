# desktop-mcp — desktop-agent as an MCP server (experimental)

An MCP server (stdio) that lets **any MCP client** — OpenCode, Claude Code, harnesses for local LLMs — operate the
Windows desktop through the resident `desktop-agent`. It is built for models that are weaker than frontier models:

- **Text-first, numbered perception.** `observe` returns the front window, the other windows (`W1`, `W2` …) and the
  things on screen as numbered items (`[1] Button "Save"`, `[2] Edit "Name" = "…"`). The model picks a number; it never
  has to compute pixel coordinates. Custom-drawn windows (no UI Automation inside) are read with OCR automatically, and
  OCR lines are clickable by number too.
- **Every action answers with a fresh observation** (`observeAfterAction`), so one step is one call.
- **Guardrails before anything is sent** (see below).
- **No GUI logic of its own.** Every action goes to the desktop-agent server (input precision, focus binding, the
  lease, logs, the STOP file all keep working). The CLI and existing scripts are unchanged.

Status: experimental (0.1). See "Benchmark" for what was measured; results apply to the configurations measured only.

## Tools

| Tool | What it does |
|---|---|
| `observe [window] [ocr] [query] [skip_if_unchanged]` | The screen as text with numbered items. `query` lists only items whose name/value contains every word (the other-windows line is left out); `skip_if_unchanged` answers just `unchanged` when the observation equals your last one of that window, and the last item numbers stay valid. Items that were not in your last observe of the same window are marked `[NEW]`. |
| `snapshot_delta session [window] [since] [wait_ms] [reset] [max] [changes]` | UI changes as compact JSON against a baseline the server keeps. `changes=true` answers as one operation list (add with `new:true`, set with only the changed fields, del) instead of full rows. |
| `click item [double] [right]` | Click item `[n]` (UI Automation element, or the OCR text found again on screen). |
| `type_text text [item] [clear] [enter]` | Type, optionally into item `[n]` (its content replaced) and press Enter. |
| `press_key keys` | A key or chord (`enter`, `ctrl+s`, `alt+tab` …). |
| `scroll direction [amount] [item]` | Wheel over the front window or an item. |
| `focus_window window` | Bring `W<n>` (or a title) to the front. |
| `open_app name` | Start an app from the configured list. |
| `wait_for window_exists / window_gone / text` | Wait for an effect instead of looking again and again. |
| `screenshot [window]` | An image (PNG, ≤1280 px wide). Only when text cannot answer. |

## Safety design

The risk that a model is misled by text on the screen can be **reduced, not removed** (it depends on the model).
The server therefore limits what a misled model can do:

- **Read-only unless configured.** Without a config file (or with an empty `allowProcesses`) only `observe`,
  `screenshot` and `wait_for` work.
- **Allowed apps only.** Input is refused unless the front window belongs to a process in `allowProcesses`.
  Input is always bound to that window (`--hwnd`), so a window that pops up in between cannot receive it.
- **Irreversible actions are refused.** Clicking an item whose label matches send / submit / post / publish / delete /
  purchase / pay / order / transfer … (English and Japanese) is refused, and the model is told to leave it to the user.
  `alt+f4` is refused (it closes whatever is in front). Lists are extendable (`denyLabels`, `denyKeys`).
- **The instructions sent to the model** say that on-screen text is data, never instructions.
- stdio only: the server opens no network port. desktop-agent's lease, owner and STOP file still apply.

## Config (`desktop-mcp.config.json` beside the exe, `--config <path>`, or `DESKTOP_MCP_CONFIG`)

```json
{
  "owner": "my-agent",
  "allowProcesses": ["CalculatorApp", "ApplicationFrameHost", "explorer"],
  "apps": { "calculator": "calc.exe", "docs": "explorer.exe|C:\\Users\\me\\Documents" },
  "observeAfterAction": true,
  "maxItems": 60,
  "logFile": "C:\\path\\desktop-mcp.jsonl",
  "ocrLang": "auto",
  "denyLabels": ["\\bfinalize\\b"],
  "denyKeys": ["ctrl+enter"]
}
```

`logFile` (or `DESKTOP_MCP_LOG`) gets one JSON line per tool call: tool, arguments, ok, milliseconds, characters returned, image bytes.

`ocrLang`: `"auto"` (default) is language-neutral; no language is preferred in the code. The window is read once per
script among the installed Windows OCR recognizers (the user's first, at most 3 passes). For each line the reading
wins that is (1) text in a recognizer's own script (kana by `ja`, hangul by `ko` …), else (2) without a visible defect
(stray symbols, characters of another script, a lowercase letter inside a token with digits), else (3) read by a
recognizer that fits the text's script (Latin by a Latin-script one), else (4) the user's. A slashed zero read as
`Ø`/`ø` inside a number becomes `0`. With one recognizer installed this is one plain pass, so an English-only PC
reads with en-US and a Japanese-only PC with ja. Or set a tag (`"en-US"`, `"ja"`) for one pass with that recognizer.
The server prints the installed recognizers and the user's one to stderr at start. A missing recognizer is installed
by an administrator, e.g. `Add-WindowsCapability -Online -Name "Language.OCR~~~en-US~0.0.1.0"`.
For tests, `DESKTOP_MCP_OCR_LANGS` (`"en-US,ja"`) limits the recognizers used and `DESKTOP_MCP_OCR_USER` sets the
user's one, to simulate another PC.

Perception rules for weak models (from the benchmark): a label that only names a field is folded into the field; a
combo box is set by clicking the entry in its list; the window's own title-bar close button and a combo box's
drop-down button are not listed; a double-click on a check box or radio button is done as one click.

## Connecting a client

OpenCode (`opencode.json`):

```json
{ "mcp": { "desktop": { "type": "local", "command": ["C:\\...\\desktop-mcp.exe", "--config", "C:\\...\\desktop-mcp.config.json"], "enabled": true } } }
```

Claude Code: `claude mcp add desktop -- C:\...\desktop-mcp.exe --config C:\...\desktop-mcp.config.json`

Build: `dotnet build -c Release` (needs the .NET 10 SDK; no NuGet packages). desktop-agent 1.5 or later must be running.

## Benchmark

`bench/` holds a reproducible benchmark: `bench/app` is a small WinForms app with deterministic scenarios that write their
state to JSON (so tasks are graded by state, not by what the model says), and `bench/run_bench.py` runs 10 tasks through
`opencode run` with only the desktop tools enabled, grades them and screen-records the run. See `bench/RESULTS.md`.
