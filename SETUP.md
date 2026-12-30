# Setup Guide — Agent Hands Kit

**How Agent Hands Kit gets installed: an AI agent does it, following this guide.** There is no manual install path — this document is the procedure the installing agent follows, written so the PC's owner can read along.

---

## What you are installing

Agent Hands Kit is a set of small tools that let an AI agent **see and operate a real Windows desktop** (screenshots, UI element snapshots, clicks, typing), **run creative apps headlessly** (Blender, Inkscape, GIMP, FreeCAD, KiCad, LTspice), and optionally **synthesize Japanese speech** through VOICEVOX without touching its GUI. Everything runs locally on your own PC; the desktop agent listens on `127.0.0.1` only, with token authentication.

```mermaid
flowchart TD
    A[You] -->|one line| B[An AI agent that can run commands<br/>Claude Code / Codex / a local LLM with a shell]
    B -->|follows the procedure below| C[Installed kit on your Windows PC]
    C --> D[Your AI uses the tools:<br/>desktop agent, wrappers, VOICEVOX harness]
```

## What you need

| Item | Notes |
|---|---|
| A Windows 10/11 PC | The kit is Windows-native. You should be logged in as an administrator for setup. |
| Internet access | To download the kit and the .NET SDK. |
| .NET 10 SDK | The installing agent builds the Desktop Agent from source. Free from Microsoft. |
| PowerShell 5.1+ | Built into Windows. Nothing to install. |
| Optional: Blender / Inkscape / GIMP / FreeCAD / KiCad / LTspice | Only the ones you actually want the AI to run. Install them normally; the wrappers find them automatically. |
| Optional: VOICEVOX | Only for the speech harness. Install from the official VOICEVOX site. |
| Optional: Python 3 | Only for the VOICEVOX harness (with `numpy` and `soundfile`). |

---

## The one way to install: hand it to an AI agent

If you use an AI that can **run commands on your PC** — for example Claude Code, the Claude desktop app in a code/agent session, OpenAI Codex, or a local LLM with shell access — you do not need to touch a terminal yourself. Give the AI one sentence:

**Copy-paste prompt:**

```text
Set yourself up to operate this PC. Apply https://github.com/thanatos333/agent-hands-kit.
```

That is enough: the agent reads the repository, finds the instructions meant for it, and follows the procedure below. You can write the sentence in any language. (Tested in the field: given a nearly identical sentence, an agent completed the installation on its own.)

The agent may stop to ask before running a command or building. Approve the steps you are comfortable with. **Installation is finished when the agent shows you a line starting with `DOCTOR_OK`** — not when it just says "done".

**Longer prompt, if you want a report at every step:**

```text
Read the setup guide at https://github.com/thanatos333/agent-hands-kit/blob/main/SETUP.md
and set up Agent Hands Kit on this Windows PC, following the procedure in that guide.
Rules: work step by step; after each component, run its verification check and
show me the result line (success lines end with _OK). Do not skip the Desktop
Agent screenshot test. If a step fails, show me the error and your fix before
continuing. When everything is done, give me a short summary of what is
installed and where.
```

What happens next: the AI clones the repository, builds the Desktop Agent, registers its startup task, copies the tools, and runs the checks. You only watch and answer questions if it asks. Expect it to take a few minutes, most of it the first .NET build.

---

## The procedure (for the installing agent)

You only need the parts the user will use. The Desktop Agent is the core; everything else is optional and independent. Steps 0–2 are required; Steps 3–5 only for apps the user has.

### Step 0 — Get the files

- **With git:** `git clone https://github.com/thanatos333/agent-hands-kit.git`
- **Without git (beginner-friendly):** open the repository page, click **Code → Download ZIP**, and unzip it anywhere (for example `C:\agent-hands-kit`).
- **Installing without network** (an agent in a sandbox, an offline PC): if the kit is already on the PC — a clone, an unzipped ZIP, or another installed copy — copy that folder instead, e.g. `robocopy D:\path\to\agent-hands-kit C:\agent-hands-kit /E /XD .git`. Every later step works from that local folder; nothing below downloads anything except the .NET SDK, which must already be installed for Step 1 (check: `dotnet --version`). If a sandbox blocks the copy or the build, run those commands outside the sandbox — they only read the kit folder and write to `%USERPROFILE%\tools\` and your home folder.

### Step 1 — Desktop Agent (the GUI hands)

This is a small C# program. You build it once; it then lives in `%USERPROFILE%\tools\desktop-agent\` and starts automatically at logon.

1. Install the **.NET 10 SDK** from Microsoft's site (free). Check it worked: open PowerShell and run `dotnet --version`.
2. Build and place the agent (run inside the unzipped/cloned folder):

```powershell
dotnet publish components\desktop-agent -c Release -o $env:USERPROFILE\tools\desktop-agent
```

3. Register the logon task. The task name matters — the client looks for exactly `AronaDesktopAgent`:

```powershell
$exe = "$env:USERPROFILE\tools\desktop-agent\desktop-agent.exe"
$action    = New-ScheduledTaskAction -Execute $exe -Argument "serve"
$trigger   = New-ScheduledTaskTrigger -AtLogOn
$principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
Register-ScheduledTask -TaskName "AronaDesktopAgent" -Action $action -Trigger $trigger -Principal $principal
Start-ScheduledTask -TaskName "AronaDesktopAgent"
```

The first time the server starts, it creates its own access token at `%USERPROFILE%\tools\desktop-agent\token.txt`. You never need to open that file; the client reads it for you. The agent also shows a tray icon while it runs.

4. **Verify** (this is the important part):

```powershell
& $env:USERPROFILE\tools\desktop-agent\desktop-agent.exe status
& $env:USERPROFILE\tools\desktop-agent\desktop-agent.exe screenshot --scale 0.5
```

The first command prints a JSON status. The second saves a screenshot of your desktop into `%USERPROFILE%\tools\desktop-agent\shots\` — open it and confirm it really shows your screen. From now on, any AI on this PC can drive the desktop through the thin client:

```powershell
powershell -ExecutionPolicy Bypass -File components\desktop-agent\desktop.ps1 status
```

Full command list and design notes: `components/desktop-agent/README.md`.

### Step 2 — PowerShell tools

A folder of single-purpose tools (background jobs, output capping, document text extraction, web reading, file search, delegation helpers, and the self-check `doctor.ps1`). Since v0.5 they need **no environment variable**: each tool takes its home folder from its own location (`<home>\tools\<tool>.ps1` → home is `<home>`). The optional variable `AGENT_HOME` overrides that. No tool ever falls back to the drive root.

1. Pick a home folder, for example `C:\agent-home`, and copy the contents of `components\powershell-tools\` and `components\app-wrappers\`, plus `ahk-manifest.json` from the kit root, into `C:\agent-home\tools\`:

```powershell
robocopy components\powershell-tools C:\agent-home\tools /E
robocopy components\app-wrappers    C:\agent-home\tools /E
copy ahk-manifest.json C:\agent-home\tools\
```

2. (Optional) only if you want the home somewhere else than the folder above `tools\`: `[Environment]::SetEnvironmentVariable('AGENT_HOME', 'D:\somewhere', 'User')`, then open a new PowerShell window.
3. Verify the whole install with the self-check (it changes nothing):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File C:\agent-home\tools\doctor.ps1 -Deep
# last line: DOCTOR_OK checks=<n> warn=<n>   (or DOCTOR_FAILED ... next: <what to do>)
powershell -NoProfile -ExecutionPolicy Bypass -File C:\agent-home\tools\tool-help.ps1 -List
```

Notes for beginners:

- If Windows refuses to run a script ("running scripts is disabled"), the `-ExecutionPolicy Bypass` in the examples handles it per-run. Alternatively, allow local scripts for your account once: `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned`.
- A few tools (`delegate.ps1`, `run-scheduled.ps1`) are working examples from the author's own local-LLM setup. Treat them as templates to adapt, not turnkey features.
- Every tool prints its verdict on the **last line**: `*_OK` means success, `*_FAILED <reason>` means failure. See `components/powershell-tools/INDEX.md` for the list.

### Optional Windows vision and adaptive MCP profile

For an existing standard v0.23.0 installation, skip reinstalling the base kit.
From a trusted checkout, close active AHK jobs and use the following upgrade
when the user requests local AI, parallel vision, GPU tracking or adaptive MCP.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Install-Vision.ps1 -Codex -Compact
```

Use the current main checkout for this upgrade. Close the MCP server before
upgrading. A recognized ahk-vision entry from this installer keeps its venv,
model settings and registration. Omit -Model when upgrading that entry.
-Compact writes compact.enabled beside the wrapper. AHK_MCP_COMPACT=0
overrides the marker. Custom registrations need the manual procedure below.

Needs Python 3.10+ x64, .NET 10, Visual Studio C++ x64 tools and Windows SDK
with fxc. Omit -Codex for other MCP hosts. -CpuOnly skips native GPU enablement.
The default classifier learns from a box. Optional -Model takes a trusted local
YOLO11 ONNX path. The installer stages and tests before replacing binaries,
leaves backups and prints the MCP location. Expect DOCTOR_OK and VISION_INSTALLED.
Restart the host, check that vision guide and status respond, and verify an
actual shadow track before claiming GPU performance. See
[the quick guide](desktop-agent-macos/mcp/ADAPTIVE.md) for details.

### Step 3 — App wrappers (Blender / Inkscape / GIMP / FreeCAD / KiCad / LTspice)

Nothing to configure: install the apps you use (normal Windows installers), and the wrappers locate them under Program Files, `%LOCALAPPDATA%\Programs`, or the PATH.

Quick test that needs no creative app — the image preview tool:

```powershell
powershell -ExecutionPolicy Bypass -File C:\agent-home\tools\img-peek.ps1 -Image C:\path\to\any.png
# last line: IMGPEEK_OK <preview path> size=... src=...
```

Then, for an app you installed, e.g. Blender with your own script:

```powershell
powershell -ExecutionPolicy Bypass -File C:\agent-home\tools\blender-run.ps1 -Script C:\path\to\your_script.py
```

Success is judged by the declared output files, not just the exit code. Details: `components/app-wrappers/INDEX.md`.

### Step 4 — VOICEVOX harness (optional, Japanese speech)

Lets an AI synthesize speech through the VOICEVOX engine API — no GUI clicking, with the accent/pitch plan printed and the output verified by measuring its pitch (F0) contour.

1. Install **VOICEVOX** from its official site (default install location is fine).
2. Install **Python 3**, then create a virtual environment next to the harness files and add the two libraries:

```powershell
copy components\voicevox-harness\vv_harness.py C:\agent-home\tools\
copy components\voicevox-harness\vv-say.ps1   C:\agent-home\tools\
cd C:\agent-home\tools
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install numpy soundfile
```

(The wrapper finds `vv_harness.py` beside itself and the `.venv` Python automatically; or set `VV_HOME` / `VV_PYTHON` to point elsewhere.)

3. Synthesize a test line (speaker 10 = Amahare Hau, normal style). VOICEVOX speaks Japanese, so the input text is Japanese ("Nice to meet you. Can you hear my voice?"):

```powershell
powershell -ExecutionPolicy Bypass -File C:\agent-home\tools\vv-say.ps1 -Text "はじめまして。私の声、聞こえてますか？" -Speaker 10
# last line: VV_OK <wav path>
```

The engine starts automatically if VOICEVOX is not running. Play the WAV to hear the result. Details: `components/voicevox-harness/README.md`.

### Step 5 — Notification watcher (optional)

A small helper that turns Windows notifications into an event source for agents. Source is in `components/notification-watcher/`; build and storage paths are environment-variable driven. Most users can skip this on day one.

---

## Connecting your AI to the kit

- **AI running on the same PC** (Claude Code, a local LLM, etc.): it just runs the commands above — `desktop.ps1` for the desktop, the wrappers for apps, `vv-say.ps1` for speech. Point it at **[AGENTS.md](AGENTS.md)** (the operating procedure for agents) and `ahk-manifest.json` (the machine-readable tool list); the component READMEs and INDEX files have the details.
- **AI running elsewhere** (a cloud assistant): it needs a way to reach your PC. The author's setup uses SSH over a private network (Tailscale) for commands, plus a shared folder as a "file mailbox" for instructions and results — see `mailbox/` and `patterns/` in this repository. The desktop agent itself is never exposed to the network; the AI talks to the PC, and the PC talks to the agent on localhost.

## Final check — the two-minute drill

Finish with this end-to-end test. Ask your AI:

0. Run `doctor.ps1 -Deep` and confirm the last line is `DOCTOR_OK ...` (it checks paths, versions, the running server and that a real screenshot is not blank).
1. Take a screenshot with the desktop agent and describe what is on screen.
2. Run `img-peek.ps1` on that screenshot and confirm the last line is `IMGPEEK_OK ...`.
3. If you installed the VOICEVOX harness, synthesize one line and confirm `VV_OK`.

If all three pass, your AI has eyes, hands, and a voice. 🎉

## Troubleshooting

| Symptom | What it means / what to do |
|---|---|
| Not sure what is missing | Run `doctor.ps1` (Step 2). Each failed check names its `fix`. |
| A desktop-agent call returns `"ok": false` with a `"code"` | Look the code up in [AGENTS.md](AGENTS.md), section 5 "Error codes". Nothing beyond the error happened (e.g. a refused paste pressed nothing). |
| `paste` is refused ("clipboard readback …") | Another program is using the clipboard. Use `paste --fallback type <text>` (types the text when the clipboard cannot be trusted) or `type <text>`. |
| Closing an app fails because focus moved | Use `desktop-agent close <hwnd>` instead of `key alt+f4`: it needs no focus and only closes that window. |
| Folders like `C:\fetched`, `C:\state`, `C:\out-overflow` appeared | Left over from kit versions before v0.5, when `AGENT_HOME` was unset. v0.5 tools never write there; doctor lists them. A human can move or delete them. |
| `dotnet` not recognized | The .NET SDK is not installed, or the PowerShell window predates the install. Install the SDK and open a new window. |
| "running scripts is disabled on this system" | Use `-ExecutionPolicy Bypass` per run (as in the examples), or `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned` once. |
| Desktop agent client says "token file not found" or "cannot reach the server" | The resident server is not running. Start it with `Start-ScheduledTask -TaskName "AronaDesktopAgent"`, then retry. |
| Screenshot command refuses, mentioning a locked desktop | By design: the agent refuses to operate while the screen is locked or a UAC secure desktop is showing. Unlock the PC and retry. |
| A wrapper ends with `_FAILED` | Read the reason on that same line — it names the missing app, file, or output. Also confirm the app itself is installed. |
| `vv-say.ps1` ends with `VV_FAILED no python found` | Create the `.venv` next to `vv-say.ps1` (Step 4), or set `VV_PYTHON` to your Python. |
| `VV_FAILED` mentioning the engine | VOICEVOX is not installed, or its engine failed to start. Start VOICEVOX once by hand, then retry. |

## Safety, in one paragraph

The Desktop Agent only listens on `127.0.0.1` and requires a per-user token; it logs every action and can be stopped from its tray icon, with the `stop` command, or by placing a `STOP` file next to it. It is a tool for **your** PC and **your** AI — read `SECURITY.md` before use, and never expose the agent port to a network.
