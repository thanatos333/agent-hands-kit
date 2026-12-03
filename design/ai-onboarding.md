# Design: letting a newly introduced AI find, use and extend the whole kit

Status: **approved design** (2026-12-03), being implemented for **v0.7** (desktop-agent 1.7.0). Everything below ships in v0.7.
Scope: Agent Hands Kit as of v0.6.0 (desktop-agent 1.6.0).

## 1. Goal and how we will know it worked

An AI that is handed this repository and nothing else (another Claude session, Codex, Gemini, a local LLM with a shell)
should, without human help:

1. find every capability it needs for a task,
2. use it correctly (judge results by codes and markers, not by prose),
3. build a detector for its own task, verify it, get fire rights, and run a reflex that works.

**Success is measured, not argued** (the kit's own principle: trust what you measured). Before any of this is built,
run a baseline trial on v0.6 with fresh agents (section 6). After each phase, run the same trial. Report time to the
first verified reflex, the number of human interventions, the errors hit, and the tokens read.

## 2. Evidence: what happened when an AI (the author of this proposal) built reflexes

The design below rests on one real case: the real-time control prototype (December 2026, a game re-boarding task,
84 recorded runs) and the port of its design to desktop-agent 1.6. The agent was experienced with the kit and still
lost most of its time in the places below.

| # | What happened | Cost | What would have prevented it |
|---|---|---|---|
| E1 | Detector calibrated on JPEG crops; live raw frames scored 0.685 where JPEG gave 0.83. Prompts were missed silently. | Runs wasted before the cause was found | Calibrate on the live path by default (done in 1.6); **a live check before rights are trusted** |
| E2 | The game window moved by tens of pixels after a restart. Every detector and click used absolute screen coordinates; reloads failed with misleading errors ("no dialog"). | Hours of debugging; an attempted wrong fix (editing coordinates) had to be reverted | **Window-anchored rects** and an environment fingerprint that marks detectors stale |
| E3 | A prompt (`[F]: climb`) was assumed to mean "touching the vessel". It also appeared on open ground. | A design idea built on a wrong meaning | A detector must state **what a positive means and what it does not**, with evidence |
| E4 | A "hatch near the screen centre" detector was proposed; the hatch is hidden behind the character in every success frame. | Design time | A **feasibility step**: look at positive frames before designing a detector |
| E5 | Labelled data was scarce: 7 positives in 3,001 recorded frames. Labelling was done by using an older detector as an oracle; the hardest negatives were found by sorting negatives by score. | Most of the offline work | **Recording, labelling and hard-negative mining as tools**, not ad-hoc scripts |
| E6 | The detector fired, the key was sent, and nothing happened (9 of 17 fires). Logs could not say why. Saved frames at the fire showed the character still moving or in the air. | Two measurement rounds | **Outcome tracking** (did the expected result follow?) and frames by default when outcomes fail |
| E7 | The keys a reflex actually sent were not logged at first. | One analysis round | Done in 1.6 (`then` in events) |
| E8 | A desktop lease held by another agent stopped a run at "focus"; the error with `code`, `hint` and `detail.holder` made the cause clear in one step. | Minutes, thanks to the error design | Keep and extend this style (section 4.6) |
| E9 | The fire-rights gate refused a watch on a detector whose calibration had failed; the refusal carried the calibration numbers. | None: it prevented a bad run | Keep; make the state model explicit (section 4.2) |
| E10 | Making a template took manual steps: find the text line, crop it, pick the key color by a median. | Tedious, error-prone | A **suggest** step that proposes a template and key color from one positive sample |
| E11 | The resident model was told a guessed hint ("the side of the cone"). The success frames showed a different spot; with the observed fact, runs went from 4/10 to 8/10. | Several rounds | Teach the pattern "read facts off success frames" (in `patterns/reflex-watch.md`) and make frames easy to collect |

What helped most was not reading documents: it was **responses that carried their own next step** (E8, E9) and
**artifacts that showed what really happened** (E6, E7). That is the main lever of this design.

## 3. The original five ideas, assessed

| Original idea | Verdict | Why (evidence) | What it becomes |
|---|---|---|---|
| 1. AI-readable guide to all features | **Keep, but small and generated** | The kit already has AGENTS.md, the manifest and ~90 KB of docs (~25k tokens to read all). Docs drift from code; a third guide would too. The agent in E1–E10 had read the docs; what it lacked was answers at the moment of use. | `capabilities` from the binary itself (4.1) + AGENTS.md as a short procedure index that points to it |
| 2. Detector registry with fire-rights status | **Keep, extend** | `detector list` exists in 1.6 but shows only `fire` and samples. E2, E3 and E6 show that "has fire rights" is not enough: is it still valid here (stale)? what does it mean? does it work in practice? | Lifecycle states + per-detector card with meaning, anchor, freshness, live results (4.2, 4.3) |
| 3. Guided flow: offline check → calibration → fire rights | **Keep, the highest value** | E1, E4, E5, E10 were the biggest costs. But the flow must not end at calibration: E1 and E6 were invisible offline. | A state machine from recording to **shadow trial**, each step returning the next command (4.4) |
| 4. Errors that teach | **Keep, extend to successes** | Already the best part (E8, E9). Gaps: success responses that are weak but say nothing (a margin of 0.051 passes), and no machine-readable catalogue. | `next` and `warnings` on every response; error catalogue generated from code (4.6) |
| 5. Seed templates | **Change to recipes, lower priority** | Pixel templates do not transfer between apps, fonts, themes or scaling; E1/E2 show how fragile they are even on one PC. What transfers is the *shape* of a detector and its sampling plan. | Parameterised recipes ("colored text prompt", "HUD indicator", "dialog appeared") (4.7) |

Additions the original list did not have: window anchoring (4.3), outcome tracking (4.5), and an onboarding trial with a
test app so the whole thing is measured (section 6).

## 4. Design

### 4.1 One source of truth: `desktop-agent capabilities`

- A new offline command prints JSON generated from the code: every command with its arguments, defaults, which gates
  apply (lease, `--hwnd`, elevation), its error codes, and a one-line "use when". Errors carry `code`, `meaning`, `next`.
- `ahk-manifest.json` points to it instead of copying lists. The tables in the desktop-agent README and AGENTS.md
  section 5 are generated from the same data by a small script, so docs cannot drift from the code.
- `capabilities --task <words>` returns the commands and recipes relevant to the words (keyword match, no model), so an
  agent asks for "react to a prompt in a game" and gets the reflex path, not 60 commands.
- AGENTS.md stays the procedure ("first five minutes", rules) and becomes shorter: reference material moves to
  `capabilities`.

### 4.2 Detector lifecycle and registry

Each detector has an explicit state. Only `armed` (and, with a flag, `calibrated`) may press keys.

```
draft --sample--> sampled --calibrate ok--> calibrated --shadow trial ok--> armed
  ^                  ^                          |                              |
  +--- edit ---------+------ stale (anchor/env/template changed) <-------------+
```

- **calibrated**: positives and negatives separate by the margin (1.6 rule), **on a held-out part of the samples as
  well** (calibrate on 2/3, report the margin on the rest), so a margin that only exists on the training samples shows.
- **shadow trial**: a notify-only watch runs during real work for N minutes or K fires; the agent (or a human) labels
  what each fire really was from the saved frames (`detector review`). Rights become `armed` only if the shadow trial
  had no false fire. This is the live check that would have caught E1 on day one.
- **stale**: set automatically when the window anchor, the screen fingerprint (resolution, DPI, window client size) or
  the detector definition no longer matches the calibration. A stale detector keeps its data but loses rights until
  `detector verify` (a quick live re-check on new samples) passes.
- `detector show <id>` (one card) and `detector list` (one line each) give: state and why, meaning / not-meaning,
  anchor, calibration margin (train and held-out), shadow results, last fire, outcome rate (4.5), and the exact next
  command. Text first, for agents.
- `detector report` writes a self-contained HTML page of the registry for humans (cards with template, sample
  thumbnails, scores, state and outcome rate) under the shots folder. Nothing is served or uploaded.
- `detector export <id> --out f.zip` / `detector import f.zip` move a detector (definition, template, samples,
  calibration, fingerprint) to another PC or agent. **Rights never travel**: an imported detector arrives `sampled`
  and must calibrate and pass a shadow trial on the new PC.
- Detectors get two required text fields at `detector add`: `meaning` ("the board prompt is on screen") and
  `notMeaning` ("does not prove the character touches the vessel"). E3 is a wrong-meaning error, not a pixel error.

### 4.3 Window-anchored detectors and environment fingerprint

- `--anchor <process or title>` makes `rect` relative to that window's client area. The watcher resolves the window
  each tick (cached, re-resolved on failure); if the window is gone or minimized, the watch is idle, not firing on
  whatever is now at those coordinates.
- Each calibration stores a fingerprint: monitor layout and DPI, the anchor window's client size, and the app's
  executable version where readable. A mismatch makes the detector `stale` with a `next` that says what changed.
- 1.6 detectors (absolute rects) keep working; `detector list` marks them `unanchored` with a suggestion.

### 4.4 Guided build flow (each step returns the next one)

| Step | Command (new unless noted) | What it adds |
|---|---|---|
| 0. Feasibility | `detector record <name> --anchor w --rect r --every 200ms --for 60s` | Collects frames of the region during real work into a session folder (ring buffer, PNG). Answers "is the thing even visible?" (E4) before any detector exists |
| 1. Suggest | `detector suggest --from <frame> [--point x,y]` | Proposes a rect, a template crop and a key color from one positive frame (E10); the agent can edit them |
| 2. Define | `detector add` (1.6) + `meaning`, `notMeaning`, `anchor` | |
| 3. Label | `detector label <session>` | Scores every recorded frame with the draft detector, sorts them, and writes a contact sheet (small JPG grid with scores) plus a JSON list the agent edits to mark pos/neg. Hard negatives come first (E5) |
| 4. Calibrate | `detector calibrate` (1.6) + held-out margin + warnings | Warns on: few hard negatives, margin < 2× minimum, JPEG samples, samples from a different fingerprint |
| 5. Shadow | `watch` with `"shadow":true` + `detector review` | Live notify-only trial with frames; the agent labels each fire; zero false fires → `armed` |
| 6. Use | `watch` with `expect` (4.5) | Outcome tracking from the first real use |

Every response of steps 0–5 contains `state` and `next` (a literal command), so an agent can follow the flow by
reading only responses. `detector status <id>` answers "where am I in this flow?" at any time.

### 4.5 Outcome tracking: did the reflex achieve anything?

- A watch may declare `"expect":{"det":"in_vessel","withinMs":1500}`. After a fire, the server watches the expected
  detector and writes an `outcome` event: `confirmed` (with latency) or `unconfirmed`.
- `detector show` reports per detector: fires, confirmed, unconfirmed. An unconfirmed rate above a threshold adds a
  warning with a `next`: look at the saved frames of the unconfirmed fires (frames are saved by default for watches
  that have `expect`, kept for the last 20 fires).
- This turns E6 (9 of 17 fires did nothing, cause unknown for two rounds) into a first-run observation.

### 4.6 Responses that teach

- Every error keeps `code`, `hint`, `detail` (1.4 style) and gains `next`: an exact command or a short list of them.
- Successful responses may carry `warnings[]` with `code` and `next` (weak margin, stale anchor, plan superseded before
  it pressed anything, watch expired without firing). Silence must mean "nothing to worry about".
- The catalogue of codes, meanings and next steps lives in code and is emitted by `capabilities` (4.1).
- Long help stays out of responses: one line of `next`, a pointer (`see: capabilities --code X`) for more.

### 4.7 Recipes instead of seed templates

Recipes are small JSON files in `components/desktop-agent/recipes/`, without app-specific pixels:

- `text-prompt` (colored text that appears near a fixed place: keyed template, look-alike prompts as negatives),
- `hud-indicator` (a colored element that is present in one state: color fraction, anchor to the window corner),
- `dialog-appeared` (a window-exists condition, no pixels at all: use UIA, not a detector),
- `region-changed` / `region-stable` (no detector: use `wait-for` / `screenshot --changed`).

Each recipe says which kind to use, the parameters to fill, the sampling plan (how many positives, which negatives),
and when *not* to use a pixel detector at all. `detector add --recipe text-prompt ...` fills the defaults.

## 5. Release plan: everything in v0.7

Decision (2026-12-03): all of section 4 ships in v0.7 (desktop-agent 1.7.0), with the project site. Built in this order,
so that each step can be tested on the previous one:

| Step | Contents | Test before moving on |
|---|---|---|
| 0 | Baseline onboarding trial on v0.6 (section 6), with the test app built first | baseline numbers recorded |
| 1 | 4.3 anchoring + fingerprint/stale; detector schema version 2 (1.6 detectors load as `unanchored`) | move/resize the test app window: detectors follow, or go stale with a `next` |
| 2 | 4.2 lifecycle states, `meaning`/`notMeaning`, held-out margin, `detector show/status` | states and transitions on the test app |
| 3 | 4.6 `next`/`warnings` on every response; error catalogue in code | every error code reachable in tests returns a runnable `next` |
| 4 | 4.5 `expect` and outcome events; default frames for watches with `expect` | confirmed and unconfirmed outcomes on the test app |
| 5 | 4.4 `record`, `suggest`, `label` (contact sheet), shadow watches, `review` | full flow from nothing to `armed` on the test app |
| 6 | 4.1 `capabilities` (+ `--task`, `--code`) and the generated tables in README / AGENTS.md | generated tables equal the committed ones (a check script) |
| 7 | 4.7 recipes | `detector add --recipe` on the test app |
| 8 | Docs: AGENTS.md procedure, pattern update, manifest 0.7.0; project site (docs/*.html): v0.6 reflexes and the v0.7 AI onboarding | site pages render; links work |
| 9 | Onboarding trial on v0.7 (section 6), compared with the baseline | report |

Also in v0.7 (decision 2026-12-03): the HTML registry report and detector export/import (4.2), built after step 7.
Not planned: a long tutorial for AIs, app-specific template packs in the kit.

Release: the production desktop agent is replaced at the end of the release (rebuild with `dotnet publish`, then restart
the scheduled task), together with the maintainer. All tests run on a second instance (`DESKTOP_AGENT_PORT`).

## 6. Onboarding trial (how the design is tested)

- **Test app** (`components/reflex-gym/`): a small "reflex gym" window shipped as a test fixture (WinForms, no network): a figure that moves with
  W/A/S/D, a colored prompt that appears only near a target for a short time, a HUD indicator that turns on after the
  correct key, a look-alike prompt elsewhere, and an option to move the window or change its size (E2). It gives every
  agent the same task on any PC, without a game.
- **Task given to a fresh agent**: "Here is the repository. Make the figure enter the target using a reflex. Show that
  it worked." Nothing else.
- **Measured**: time and tokens to the first confirmed outcome; human interventions; error codes hit; whether it built
  a detector with fire rights through the intended path (or bypassed it); false fires in the shadow trial.
- **Agents**: a fresh Claude Code session and Gemini (Antigravity) on the same PC, each run twice; baseline on v0.6,
  then on v0.7.

## 7. Decisions (2026-12-03)

- This document lives in `design/` (not `docs/`, which is the published site). English only.
- The test app ships as `components/reflex-gym/`.
- Trials: a fresh Claude Code session and Gemini (Antigravity) on the author's PC.
- Everything in this document ships in v0.7; anything with an outsized cost is raised before it is cut.
- 1.6 detectors (absolute screen rects) load as schema version 1 and keep working, marked `unanchored` with a warning.

## 8. Results (2026-12-03)

- Implemented as designed in desktop-agent 1.7.0. End-to-end test on reflex-gym (test instance): 37/37 checks.
- Onboarding trials: fresh Claude sessions; the gym's own log was the success criterion; the window jumped every 25 s
  (E2).
  - v0.6: 2/2 entered, in 483 s and 249 s. Both used screen-absolute detectors large enough to cover the jumps.
  - v0.7: 4/4 entered, in 193–204 s. All four used anchored detectors and reached `armed` through the shadow trial,
    without `--force` or `allowCalibrated`.
- Changes made because of the trials:
  - provisional `expect.minScore`;
  - edge-triggered shadow watches (12 → 3 fires to review);
  - `sample --undo` and sample sanity warnings;
  - `--mark all=real`;
  - recipe advice on `settleMs` and on the success color;
  - `seenColors` on a provisional unconfirmed outcome (both later agents guessed the success color wrong).
- Not done: Gemini. Its CLI is not available on the free tier, so it will be tried separately in Antigravity.
