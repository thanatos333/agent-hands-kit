# reflex-gym — a test fixture for reflexes

A small window that reproduces, without a game, what makes real-time GUI work hard for a model loop. Use it to learn
and test desktop-agent reflexes (`detector`, `watch`, `plan`, `events`), and to measure whether a new agent can build
one on its own (see `design/ai-onboarding.md`, section 6).

- A figure moves with **W/A/S/D** and keeps coasting after a key is released (inertia).
- A **door**: while the figure is within 28 px of it, the prompt **`[E] Enter`** is shown (yellow, above the bottom bar).
  Passing by, the prompt is visible for well under a second.
- Pressing **E** at the door enters only if the figure moves slower than 20 px/s; otherwise the attempt is logged as
  `too-fast`. (The field lesson: act after the motion has settled.)
- A **sign** elsewhere shows a look-alike prompt **`[E] Examine`** in the same place and color.
- The **HUD indicator** at the bottom right turns from red `OUTSIDE` to green `INSIDE` after entering: the success signal.
- **F5** starts a new round (new door and sign positions from the seed), **Esc** quits.

## Run

```powershell
dotnet publish components\reflex-gym -c Release -o $env:USERPROFILE\tools\reflex-gym
& $env:USERPROFILE\tools\reflex-gym\reflex-gym.exe --seed 3
```

Options: `--seed n` (positions), `--move-window sec` (the window jumps every n seconds, to test window-anchored
detectors), `--log path`, `--max-enter-speed px/s` (default 20), `--radius px` (default 28).

## Ground truth

Every round and every E press is appended as a JSON line to `%LOCALAPPDATA%\reflex-gym\results.jsonl` (or `--log`):

```json
{"ts":"...","ev":"round","round":1,"seed":3,"door":[259,108],"sign":[381,298]}
{"ts":"...","ev":"use","round":1,"t":12.48,"result":"entered","speed":4.1,"dist":12.3}
```

`result` is one of `entered`, `too-fast`, `examined-sign`, `nothing-here`. A test passes on `entered`, never on an
agent's own report. Coordinates are client-area pixels of the 800×600 window.
