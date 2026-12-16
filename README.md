# Agent Hands Kit

**Let AI agents use real Windows and Mac apps the way you do — look at the screen, click, type, check the result.**
For people running coding agents (Claude Code, Codex, local LLMs with a shell) who want them to work in GUI apps that have no API.

[![Claude drawing an illustration in MediBang Paint with mouse and keyboard only - watch on YouTube](docs/assets/demo-drawing-en.jpg)](https://youtu.be/xSapT3aN2Sw)

*Claude drawing an illustration in MediBang Paint with mouse and keyboard only, through this kit ([2-min video](https://youtu.be/xSapT3aN2Sw): real screen recording, sped up). Also: [an AI agent modelling a hinge in a CAD app](https://youtu.be/olbPBROgM3w) (full video with narration).*

## Quick start

The easiest way: paste this one line to an AI agent that can run commands on your PC (Claude Code, Codex, Antigravity, a local LLM with a shell):

```text
Set yourself up to operate this PC. Apply https://github.com/thanatos333/agent-hands-kit.
```

That's all — the agent reads this repository and follows [SETUP.md](SETUP.md) on its own. Any language works; write it in yours if you prefer. Expect a few minutes and possibly a few approval prompts; it is done when the agent shows you the self-check line `DOCTOR_OK`.

Or by hand (Windows 10/11, [.NET 10 SDK](https://dotnet.microsoft.com/download)):

```powershell
git clone https://github.com/thanatos333/agent-hands-kit.git; cd agent-hands-kit; dotnet publish components\desktop-agent -c Release -o $env:USERPROFILE\tools\desktop-agent
```

Then register the startup task and run the screenshot check in [SETUP.md](SETUP.md) (Step 1). SETUP.md also covers having a chat AI coach you step by step.

On a Mac (Apple silicon or Intel): download `desktop-agent-macos.zip` from the [latest release](https://github.com/thanatos333/agent-hands-kit/releases), unzip it, and follow [`desktop-agent-macos/README.md`](desktop-agent-macos/README.md). The Mac agent speaks the same protocol as the Windows one, so the same MCP wrapper and bridges work against either.

**For AI agents:** if you were asked to apply or install this kit, follow [SETUP.md](SETUP.md) "Way C" (Steps 0–2 are required; 3–5 only for apps the user has), then run `doctor.ps1 -Deep` and show the user its last line. Do not report success before `DOCTOR_OK`. To use the kit, start with [AGENTS.md](AGENTS.md) (operating procedure, error codes), the machine-readable tool list [`ahk-manifest.json`](ahk-manifest.json), and the self-check `components/powershell-tools/doctor.ps1`.

## From Microsoft Copilot Studio, with a stop switch

A Copilot Studio agent runs in the cloud. **PC Bridge** (`components/copilot-studio/`) lets it operate your PC: an MCP
gateway on 127.0.0.1 with Bearer-key auth, reached over HTTPS (the setup uses Tailscale Funnel). It exposes the
desktop tools (numbered on-screen items), 15 general-purpose precision tools for screens where those fail (canvas
apps, CAD, video / image editors, remote desktop) and PowerShell / file tools. `PCBridge-Setup.zip` installs it on
another PC; without admin rights or Tailscale the installer goes as far as it can and says what is missing
(`SETUP_PARTIAL`).

**You can stop it mid-task.** `control-stop.ps1 -Message "..."` makes the gateway refuse every tool call before
anything runs; the refusal tells the agent to stop and report, and carries your message. `control-run.ps1` resumes.
No restart, no re-registration.

In daily use on the author's PC since 2026-12-08: through PC Bridge, a Copilot Studio agent has maintained a YouTube
channel (end screens, cards, playlists), fixed this kit's installer and prepared this release. Registration guide
(Japanese): [`components/copilot-studio/docs/copilot-studio-registration.ja.md`](components/copilot-studio/docs/copilot-studio-registration.ja.md).

## What's inside

- **Desktop Agent** — a small resident C# program: UI Automation snapshots (stable IDs, diffs), screenshots, paste/typing input, timed mouse paths and drags, a virtual pen with pressure, pixel/histogram checks, find-image / OCR, step sequences with checkpoints and dry-run, and a focus lease so two agents don't fight over the same window. Since 1.7.2 it also has **mouse-stream**: relative mouse deltas streamed with a button held, for apps and games that read raw mouse movement rather than cursor position. Since v0.6 also **reflexes**: the agent arms "when this appears, press these keys" in the server, which reacts in tens of milliseconds while the model is still thinking — and only detectors that passed calibration may press anything. v0.7 makes this something a newly introduced AI can build on its own: the agent describes its own capabilities (`capabilities --task ...`), every response names the next command, detectors carry a meaning, follow their window, must pass a live shadow trial before they act, and every fire is checked against an expected outcome. Localhost only, token auth.
- **Desktop Agent for macOS** — a native Swift agent (`desktop-agent-macos/`) implementing the same HTTP JSON protocol on `127.0.0.1:8791` — same actions (including `step` and `mouse-stream`), same `X-Token` auth — so existing clients drive a Mac unchanged. Universal binary (Apple silicon + Intel); needs Accessibility and Screen Recording permission.
- **MCP wrapper** — a dependency-free Python stdio MCP server (`desktop-agent-macos/mcp/ahk_mcp.py`) that exposes the desktop agent's actions as MCP tools (status, screenshot, snapshot, click, key, paste, step, and more), so MCP hosts such as Claude Desktop can operate the machine directly. Works against both the Windows and the macOS agent.
- **App wrappers** — headless runs of Blender / Inkscape / GIMP / FreeCAD / KiCad / LTspice, judged by the files they produce.
- **VOICEVOX harness** — Japanese speech synthesis through the engine API, verified by measuring the output's pitch contour.
- **Copilot Studio (PC Bridge)** — lets a Microsoft Copilot Studio agent operate the PC: an MCP gateway with Bearer-key auth, general-purpose precision tools for screens where numbered UI items fail (canvas apps, CAD, video/image editors, remote desktop, games), a one-click installer for other PCs, and a guide to registering it (including when Copilot Studio keeps an old tool list). v0.8 adds a **stop switch**: while it is set, every tool call is refused before it runs.
- **PowerShell tools and patterns** — job control, locks, web/document reading, delegation between AIs via a shared-folder "mailbox". Every tool ends with an `*_OK` / `*_FAILED <reason>` line, so an agent can tell success from failure without reading the whole output.

Free and open source (MIT). Read [SECURITY.md](SECURITY.md) before use — an agent with these tools can do anything you can do on your desktop.

> Status: v0.10 (2026-12-15). Changelog: [Releases](https://github.com/thanatos333/agent-hands-kit/releases) · Site: https://thanatos333.github.io/agent-hands-kit/
> Everything here is a sanitized copy of tools in daily use; personal paths, names and secrets have been removed.

## The problem it solves

The execution environment (VM) of a cloud-hosted personal AI can open connections to the outside, but has no entry point that accepts connections from outside. So a setup where another AI or PC sends instructions directly to that AI (over MCP or similar) does not work.

This kit takes the other route: **AIs use the entry points built for humans — the desktop GUI, a chat input box, a shared folder — with hands they can operate.** That is how AIs get connected to each other here. In daily use, a cloud AI, a local LLM on the PC and a coding AI on the PC work together this way (verified in real operation, October–November 2026).

## Three patterns

1. **GUI hands (Desktop Agent)** — a resident agent that "looks, then operates a named element" on the interactive desktop (Windows, and macOS since v0.10). UI Automation snapshots (stable IDs, diffs and pruning to save tokens), screenshots, two input methods (paste / typing), and step sequences that wait on conditions. Localhost with token auth only; never exposed to the network.
2. **File mailbox** — instead of a direct connection, a shared folder (Google Drive etc.) is where instructions and results are handed over. Comes with a convention for a last-line marker (`*_OK` / `*_FAILED <reason> next: <retry>`) so success can be judged by machine.
3. **Consult / delegate wrappers** — turn "ask another AI" into one command, including session continuation, saving the answer to a file, and a passphrase drill to prove the route works. Delegation runs on a harness pattern: a task file with fixed premises + a prebuilt scaffold + a guaranteed reporting phase (`patterns/delegation-harness.md`).

## Layout

| Folder | Contents | Status |
|---|---|---|
| `components/desktop-agent/` | The C# / .NET desktop GUI agent + detailed README + pass-through client `desktop.ps1` | Full source (paths generalized) |
| `desktop-agent-macos/` | The Swift macOS desktop agent (same protocol as the Windows agent) + the cross-platform MCP wrapper under `mcp/` | Full source; universal binary in the release zip |
| `components/powershell-tools/` | PowerShell tools (delegation, jobs, locks, web reading, document extraction, file search, self-scheduling, etc.) + `INDEX.md` | 13 tools, including the self-check `doctor.ps1`. Since v0.5 the home folder follows the script location; `$env:AGENT_HOME` is an override |
| `components/app-wrappers/` | Batch wrappers for creative apps (Blender / Inkscape / GIMP / FreeCAD / KiCad / LTspice) + image preview `img-peek` | 7 tools + `INDEX.md`. Runs the real app headlessly and judges success by its output files |
| `components/voicevox-harness/` | Speech synthesis harness that drives VOICEVOX without its GUI (engine API). Shows the accent/pitch plan and verifies the output WAV by measuring F0 | `vv_harness.py` + `vv-say.ps1`. Needs VOICEVOX and Python (numpy/soundfile) |
| `components/notification-watcher/` | Helper that turns Windows notifications into an event source | Source (storage path configurable by environment variable) |
| `components/reflex-gym/` | A small test app for reflexes (v0.7): figure with inertia, a door prompt visible only nearby, a look-alike, a success HUD; its own log is the ground truth | Source |
| `components/copilot-studio/` | **PC Bridge for Microsoft Copilot Studio**: a Streamable-HTTP MCP gateway (Bearer key) that exposes desktop-mcp, 15 precision input/recognition tools and PC tools to a cloud agent, an installer + package builder (`PCBridge-Setup.zip`), and the registration / re-registration / backup guide | Gateway 1.1.0 (Python), with the user stop switch. Needs desktop-agent; desktop-mcp optional |
| `components/desktop-mcp/` | **Experimental** MCP server over desktop-agent: numbered on-screen items (observe / click / type_text ...) for models that cannot work with coordinates, plus a 10-task benchmark graded by app state, not by the model's claims | desktop-mcp 0.1 (C#). Used by PC Bridge |
| `patterns/` | Reusable pattern documents: the delegation harness, reflex watches for real-time apps (`reflex-watch.md`, v0.6, updated in v0.7) | Yes |
| `design/` | Design notes with their evidence (`ai-onboarding.md`: how v0.7 lets a new AI build its own reflexes) | Yes |
| `mailbox/` | Design and template for the file mailbox | Yes |
| `docs/` | Architecture document + project site (published with GitHub Pages) | Yes |
| `SECURITY.md` | Safety design and usage notes | Read before use |

## Design principles (learned in real operation)

- **Check only at the key points**: one check of the target and the foreground window before acting, and one check of the screen after. Checking over and over costs time and tokens. The design accepts the occasional misclick in exchange for speed.
- **Judge results by the last-line marker**: success is decided by the final `*_OK` / `*_FAILED` line, not by the body of the output. Long output is capped and the rest saved to a file (`cap-output`).
- **Trust capabilities you measured, not ones you were told about**: run a small drill (such as a passphrase round trip) through the route you will actually use before relying on it, rather than trusting what a config file says.
- **Build general parts only**: no special-purpose tools or metrics tuned to one task's failure. Keep only what helps with any task.
- **Sending tools only on explicit instruction**: tools that send messages are never used without a clear instruction from the user.

## Requirements

- Windows 10/11 (desktop agent, PowerShell tools, app wrappers)
- macOS on Apple silicon or Intel (macOS desktop agent)
- .NET 10 SDK (to build the Windows desktop agent; `PCBridge-Setup.zip` ships prebuilt binaries)
- PowerShell 5.1 or later
- Optional: a private network such as Tailscale (cloud AI ⇔ PC), shared storage such as Google Drive (mailbox)

## License

MIT License (see `LICENSE`). Free to use. Maintenance is best effort, with no warranty.

## Support

Questions and ideas are welcome in [Discussions](https://github.com/thanatos333/agent-hands-kit/discussions).

If the kit helps you, support through GitHub Sponsors is much appreciated (the Sponsor button on the repository, or `.github/FUNDING.yml`).
Without a GitHub account, you can leave a tip of any amount ($1 and up) on the [Polar tip page](https://buy.polar.sh/polar_cl_BOe4K4TOobTs8OMsZXgl50XUbXUyXalCr0nxV3jPbbm).
