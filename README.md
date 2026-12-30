# Agent Hands Kit

**Let AI agents use real Windows and Mac apps the way you do — look at the screen, click, type, check the result.**
For people running coding agents (Claude Code, Codex, local LLMs with a shell) who want them to work in GUI apps that have no API.

[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE) [![Platform: Windows | macOS](https://img.shields.io/badge/platform-Windows%20%7C%20macOS-blue.svg)](#requirements) [![MCP server](https://img.shields.io/badge/MCP-server-8A2BE2.svg)](#integrations) [![Latest release](https://img.shields.io/github/v/release/thanatos333/agent-hands-kit)](https://github.com/thanatos333/agent-hands-kit/releases)

![Agent Hands Kit at work: the kit drives Paint to draw and color a cat-eared robot](docs/assets/demo-paint.gif)

*The kit driving a real app end to end: drawing in Paint with mouse control alone - lines, color fills, and a finishing smile (real screen recording).*

More: [Claude drawing an illustration in MediBang Paint](https://youtu.be/xSapT3aN2Sw) (2-min video).

- **Clicks what it means, not where it guessed.** Links and refs open items by identity. On a real Reddit listing, coordinate clicks opened 4 of 10 target threads (27 s median); the kit opened 10 of 10 (3.6 s median).
- **Checks the result on your PC, not in the model.** `verify` judges a landing or a form state server-side: on a set of practical tasks, confirmation tokens fell 86.5% and no confirmation screenshots were needed.
- **Sends exactly once.** `transaction` runs a send or save as a checked contract: in its acceptance test, 100 of 100 confirmed with one effect each, and every blind resend refused.
- **Reacts without waking the model.** Reflexes press a key or follow a moving target in tens of milliseconds, and event-driven waits notice a new window in 0.8 ms (p95) instead of about 155 ms of polling.
- **Works with a local model too.** A local LLM on one RTX 3090 passed all 10 benchmark tasks, graded by the apps' own state, with one screenshot in total.

Works with Claude Code, Codex, Claude Desktop and other MCP hosts, Microsoft Copilot Studio, and local LLMs. Free and open source (MIT). Numbers are from the author's PC; each comes from the [release notes](https://github.com/thanatos333/agent-hands-kit/releases) or [the benchmark](components/desktop-mcp/bench/RESULTS.md).

## Windows speed profile on main

For a standard v0.23.0 installation, ask the PC agent to update from this
checkout with [Install-Vision.ps1](Install-Vision.ps1) using
`-Codex -Compact`. See [setup](SETUP.md#optional-windows-vision-and-adaptive-mcp-profile)
and the [examples and limits](desktop-agent-macos/mcp/ADAPTIVE.md#speed-profile).
This source upgrade is separate from the tagged release.

| Goal | How it works |
|---|---|
| Reduce model context | Four MCP entries expose 18 tools on demand. Short notation expands locally into checked steps. |
| Do less work on repeats | Learn verified navigation templates locally. Bind fresh labels after a restart. Select one authorized route using past outcomes and time. |
| Read a fixed icon or HUD | [Teach short states](desktop-agent-macos/mcp/ADAPTIVE.md#fixed-region-states) from verified examples or a local model. Return state changes and request a preview only when needed. |
| Reduce capture overhead | Share screen pixels with local NumPy readers, batch UI Automation properties, and slow down stable or overloaded scans. |
| React locally | Skip clean shadow regions using DXGI dirty and move metadata. Optional guarded DXGI follow separates capture, decisions and mouse dispatch. |

Start with `vision` using `{"op":"guide"}`. Use `{"op":"report"}` to compare
calls, success rates, p95 latency, image pixels, schema bytes and actual
transport. Live mouse tracking requires a separate explicit watch. Installing
this profile sends no follow input. No speculative actions are scheduled.

## Quick start

There is exactly one way to install this kit: **let an AI agent do it.** Paste this one line to an AI agent that can run commands on your PC (Claude Code, Codex, Antigravity, a local LLM with a shell):

```text
Set yourself up to operate this PC. Apply https://github.com/thanatos333/agent-hands-kit.
```

That's all — the agent reads this repository and follows [SETUP.md](SETUP.md) on its own. Any language works; write it in yours if you prefer. **Expect a few minutes and possibly a few approval prompts; it is done when the agent shows you the self-check line `DOCTOR_OK`.** There is no manual install path: the kit is designed to be set up by the agent that will use it, and SETUP.md is written as that agent's procedure.

The same one line works on a Mac (Apple silicon or Intel): the agent downloads `desktop-agent-macos.zip` from the [latest release](https://github.com/thanatos333/agent-hands-kit/releases) and follows [`desktop-agent-macos/README.md`](desktop-agent-macos/README.md). The Mac agent speaks the same protocol as the Windows one, so the same MCP wrapper and bridges work against either.

**For AI agents:** if you were asked to apply or install this kit, follow [SETUP.md](SETUP.md) (Steps 0–2 are required; 3–5 only for apps the user has), then run `doctor.ps1 -Deep` and show the user its last line. Do not report success before `DOCTOR_OK`. To use the kit, start with [AGENTS.md](AGENTS.md) (operating procedure, error codes, and a complete feature map in section 3c), the machine-readable tool list [`ahk-manifest.json`](ahk-manifest.json), and the self-check `components/powershell-tools/doctor.ps1`.

## What it can do

- **See the screen** — UI Automation snapshots with stable element IDs (plus diffs, so a second look costs fewer tokens), screenshots, find-image and OCR, pixel and histogram checks.
- **Operate apps** — click a named element instead of guessing coordinates, type or paste text, drag along timed paths, draw with a virtual pen (pressure included), scroll, and run multi-step sequences that wait on conditions and verify as they go.
- **React faster than the model thinks** — reflexes: arm "when this appears, press these keys" inside the agent, and it reacts in tens of milliseconds. Only detectors that passed calibration and a live shadow trial may press anything. A `follow` reflex tracks a moving target with prediction and corrects the real cursor, and local programs run whole fixed procedures server-side — the model's turns stay free for judgement.
- **An operator guide written for the agent** — [AGENTS.md](AGENTS.md) documents every feature of the kit and when to use it, so an agent that has just installed the kit can also drive it well.
- **Handle apps that read raw mouse movement** — `mouse-stream` streams relative mouse deltas with a button held, for games and apps that ignore cursor-position moves.
- **Run creative apps headlessly** — Blender / Inkscape / GIMP / FreeCAD / KiCad / LTspice batch wrappers, judged by the files they produce, not by exit codes.
- **Work on Windows and macOS** — two native agents, one protocol: the same clients drive either machine.

Measured in daily use on the author's machine: 492 UI operations at an 87.2% success rate, about 1.1 s median per operation.

## Why it is fast and light on tokens

Most computer-use setups stream your screen to a cloud model and let it drive every step, frame by frame. This kit observes in text, reacts locally, and calls the model in only where judgement is needed, which is why it reacts faster and costs a fraction of the tokens. It has been in daily, real-world operation since October 2026. The operating know-how is written down where agents can read it: [AGENTS.md](AGENTS.md) (including the complete feature map in section 3c) and the design notes.

- **Text first, pixels on demand.** The default observation is the UI tree, and a session delta returns only what changed: on a real application tree, 16,731 bytes shrank to 1,047 (about 94% less). A "what is in front?" check costs about 150–470 characters of text instead of a full-screen image.
- **A spinal cord under the cerebrum.** The kit splits the work the way a body does. Fast, fixed reactions — tracking a moving target, pressing a key the instant a prompt appears — run inside the agent as reflexes: detectors judge a frame in about a millisecond, without waking the model. The model is the cerebrum: it sets the goal, arms the reflex, and reads the outcome afterwards. Judgement is never spent on what a reflex can do.
- **Watching is free.** Detectors, watches, follow and local programs run inside the agent on your PC. The screen can be monitored continuously and reacted to in milliseconds while the model spends **zero** tokens — no frame stream is sent anywhere.
- **Images only when they earn their place.** A changed-region screenshot returns just the box that changed (and nothing when nothing changed); when a check fails, the answer includes a small crop of the checked area (about 6 image tokens) instead of a full screenshot.
- **Any brain, including a local one.** The kit is a tool layer, not a tied cloud service: Claude, Codex, Copilot Studio agents and local LLMs all drive the same machine through it, so the model budget goes to judgement, not to watching pixels move.

Field numbers from daily use are in "What it can do" above; the design evidence is in `design/` and the component READMEs.

## What's inside

- **Desktop Agent (Windows)** — a small resident C# program (v1.15.0): snapshots with session deltas, screenshots, input (including a pressure-sensitive virtual pen), reflexes with detectors, watches, follow and local programs, step sequences with checkpoints and dry-run, one-request goal runs (wait for a trigger, send one key, confirm the result), event-driven waits that wake on system notifications instead of polling, DXGI-accelerated screen watching, and a focus lease so two agents don't fight over the same window. It describes its own capabilities (`capabilities --task ...`), and every response names the next command, so a newly introduced AI can learn it on its own.
- **Desktop Agent (macOS)** — a native Swift agent implementing the same HTTP JSON protocol on `127.0.0.1:8791` (same actions, same `X-Token` auth). Universal binary; needs Accessibility and Screen Recording permission.
- **MCP wrapper** — a dependency-free Python stdio MCP server that exposes the agent's actions as MCP tools, so MCP hosts can operate the machine directly. Works against both agents.
- **App wrappers** — headless runs of Blender / Inkscape / GIMP / FreeCAD / KiCad / LTspice.
- **PowerShell tools and patterns** — job control, locks, web/document reading, delegation between AIs via a shared-folder "mailbox". Every tool ends with an `*_OK` / `*_FAILED <reason>` line, so an agent can tell success from failure without reading the whole output.
- **VOICEVOX harness** — Japanese speech synthesis through the engine API, verified by measuring the output's pitch contour.

Free and open source (MIT).

> Status: v0.25.0 (2026-12-29); desktop agent 1.16.0. Changelog: [Releases](https://github.com/thanatos333/agent-hands-kit/releases) · Site: https://thanatos333.github.io/agent-hands-kit/
> Everything here is a sanitized copy of tools in daily use; personal paths, names and secrets have been removed.

## Safety

An agent with these tools can do anything you can do on your desktop. The kit is built to keep that power contained:

- The desktop agents listen on **localhost only**, with token auth. They are never exposed to the network.
- Bridges that let a cloud AI reach the machine sit behind key auth, and have a **stop switch**: while it is set, every tool call is refused before anything runs.
- Read [SECURITY.md](SECURITY.md) before use.

## Design principles (learned in real operation)

- **Check only at the key points**: one check of the target and the foreground window before acting, and one check of the screen after. Checking over and over costs time and tokens. The design accepts the occasional misclick in exchange for speed.
- **Judge results by the last-line marker**: success is decided by the final `*_OK` / `*_FAILED` line, not by the body of the output. Long output is capped and the rest saved to a file (`cap-output`).
- **Trust capabilities you measured, not ones you were told about**: run a small drill (such as a passphrase round trip) through the route you will actually use before relying on it, rather than trusting what a config file says.
- **Build general parts only**: no special-purpose tools or metrics tuned to one task's failure. Keep only what helps with any task.
- **Sending tools only on explicit instruction**: tools that send messages are never used without a clear instruction from the user.

## Integrations

- **MCP hosts** (Claude Desktop and others) use the MCP wrapper above to operate a Windows PC or a Mac directly.
- **Microsoft Copilot Studio** — a cloud agent cannot reach your PC on its own, so **PC Bridge** (`components/copilot-studio/`) puts an MCP gateway with Bearer-key auth in front of the desktop tools, reached over HTTPS (the setup uses Tailscale Funnel). It adds general-purpose precision tools for screens where numbered UI items fail (canvas apps, CAD, editors, games), a one-click installer for other PCs (`PCBridge-Setup.zip`), and the stop switch described under Safety. Registration guide (Japanese): [`components/copilot-studio/docs/copilot-studio-registration.ja.md`](components/copilot-studio/docs/copilot-studio-registration.ja.md).

## Why it's built this way

The execution environment (VM) of a cloud-hosted personal AI can open connections to the outside, but has no entry point that accepts connections from outside — so a setup where another AI sends instructions directly to it (over MCP or similar) does not work. This kit takes the other route: **AIs use the entry points built for humans — the desktop GUI, a chat input box, a shared folder — with hands they can operate.** In daily use, a cloud AI, a local LLM on the PC and a coding AI on the PC work together this way (verified in real operation, October–November 2026).

Three patterns do the work:

1. **GUI hands (Desktop Agent)** — a resident agent that "looks, then operates a named element" on the interactive desktop. Localhost with token auth only.
2. **File mailbox** — a shared folder (Google Drive etc.) is where instructions and results are handed over, with a last-line marker convention (`*_OK` / `*_FAILED <reason> next: <retry>`) so success can be judged by machine.
3. **Consult / delegate wrappers** — "ask another AI" as one command, with session continuation, the answer saved to a file, and a passphrase drill to prove the route works (`patterns/delegation-harness.md`).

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
| `components/copilot-studio/` | PC Bridge for Microsoft Copilot Studio: an MCP gateway (Bearer key), precision input/recognition tools, an installer + package builder, and the registration / backup guide | Gateway 1.1.0 (Python), with the user stop switch. Needs desktop-agent; desktop-mcp optional |
| `components/desktop-mcp/` | **Experimental** MCP server over desktop-agent: numbered on-screen items (observe / click / type_text ...) for models that cannot work with coordinates, plus a 10-task benchmark graded by app state, not by the model's claims | desktop-mcp 0.1 (C#). Used by PC Bridge |
| `patterns/` | Reusable pattern documents: the delegation harness, reflex watches for real-time apps (`reflex-watch.md`, v0.6, updated in v0.7) | Yes |
| `design/` | Design notes with their evidence (`ai-onboarding.md`: how v0.7 lets a new AI build its own reflexes) | Yes |
| `mailbox/` | Design and template for the file mailbox | Yes |
| `docs/` | Architecture document + project site (published with GitHub Pages) | Yes |
| `SECURITY.md` | Safety design and usage notes | Read before use |

## Requirements

- Windows 10/11 (desktop agent, PowerShell tools, app wrappers)
- macOS on Apple silicon or Intel (macOS desktop agent)
- .NET 10 SDK (the installing agent builds the Windows desktop agent from source; `PCBridge-Setup.zip` ships prebuilt binaries)
- PowerShell 5.1 or later
- Optional: a private network such as Tailscale (cloud AI ⇔ PC), shared storage such as Google Drive (mailbox)

## License

MIT License (see `LICENSE`). Free to use. Maintenance is best effort, with no warranty.

## Support

Questions and ideas are welcome in [Discussions](https://github.com/thanatos333/agent-hands-kit/discussions).

If the kit helps you, support through GitHub Sponsors is much appreciated (the Sponsor button on the repository, or `.github/FUNDING.yml`).
Without a GitHub account, you can leave a tip of any amount ($1 and up) on the [Polar tip page](https://buy.polar.sh/polar_cl_BOe4K4TOobTs8OMsZXgl50XUbXUyXalCr0nxV3jPbbm).
