# Reflex Watches for Real-Time Apps

A model decides in seconds; some apps need an answer in a fraction of a second. Do not make the model observe faster.
Let it arm reflexes in the server, act in short chunks, and read afterwards what the reflexes did.
Commands: desktop-agent 1.6 (`detector`, `watch`, `plan`, `events`) and 1.7 (the guided build flow below); see
`components/desktop-agent/README.md`. To practise, use the kit's test app [`components/reflex-gym`](../components/reflex-gym/).

## Where this came from

A real-time control prototype (December 2026) drove a game character from a resident model loop: walk across uneven
ground to a lying lander and re-board it. The model's cycle was 1–3 s; the "board" prompt is on screen only while the
character stands within about a metre of the hatch, often for well under a second. The prototype was a Python stand-in
with the same design as desktop-agent 1.6; the numbers below are from it and are small samples.

| Change | Result |
|---|---|
| Model presses keys itself, no reflex | prompt often missed between observations |
| Reflex "board prompt visible → press B", detector calibrated on JPEG crops | live prompts missed: the same line scored 0.83 as JPEG, 0.685 raw, below the JPEG-set threshold |
| Same, samples scored through the live path | fires reliably when the prompt is up |
| Reflex presses B at once (one 80–250 ms press or two presses; keys of the model's chunk still held) | boarded on 12 of 23 fires |
| Reflex releases held keys, waits 250 ms, then presses B | boarded on 8 of 10 fires; every run that reached the hatch boarded (8/10 runs) |
| Model told the boarding spot as a fact read off the success frames, instead of a guessed wording | 4/10 → 8/10 runs over two sets |

None of the before/after pairs above is statistically significant on its own (p between 0.17 and 0.5). They are the
best evidence available, and the mechanisms cost almost nothing, which is why they are defaults.

## Give fire rights only to measured detectors

- Write each thing the agent waits for as a named detector with a small rect, and let it press keys only after calibration has separated positive from negative samples by a margin, never on a threshold someone chose by eye.

- Capture the samples through the same path the watcher uses (live captures of the rect), because a lossy copy shifts scores enough to move the right threshold, and treat a warning about JPEG samples as a reason to resample.

- Include the look-alikes among the negatives, such as the other prompts that share the same color and font, and fix the detector (tighter rect, keyed text color, a look-alike template subtracted) when they overlap, instead of lowering the margin.

- Recalibrate after any change to the detector, the app's resolution, scale or language; the server drops fire rights on change for this reason.

## Act in chunks, react in the server

- Let the model send its next one or two seconds of input as a plan and, in the same turn, the reflexes for the moment it is waiting for, so the reaction does not wait for the next observation.

- Release every held key and let the scene settle before the reflex acts, because an action taken while the character is still moving or in the air fails in ways that look random from the logs.

- Keep the reflex itself minimal (one or two keys) and leave every decision that needs judgement to the model's next turn.

- Bind reflexes to the target window (`requireHwnd`) and let them expire (`ttlMs`) when they only make sense in the current situation.

## Verify with a detector, explain with frames

- Confirm success with a second detector for the state after success (for example a HUD element that only exists inside the vessel), and never count the model's own report as success.

- Read the event log after each chunk: which reflex fired, with what score, which keys it sent, whether it was blocked.

- Save frames at each fire and look at the fires that did not lead to success before changing anything; in the prototype they showed the character still moving or in the air, which no log line did.

- Tell the model facts that were read off success frames (where exactly the character stood when it worked), and replace guessed descriptions with them; a wrong hint was worse than none.

## Build it the way 1.7 guides you (v0.7)

The prototype's detectors were built by hand by someone who already knew the pitfalls. In 1.7 each pitfall is a step
that the agent cannot skip by accident, and every response names the next command.

- Ask first, build second: `capabilities --task "<what to react to>"` returns a recipe, and some recipes say not to
  build a pixel detector at all (a real dialog is a window: wait for the window).
- Anchor the detector to the window (`--anchor <process>`, client-relative rect), so a moved window does not turn a
  working detector into a silent one; a closed window makes it idle, a changed window size makes it stale.
- Write down what a fire means and what it does not prove (`--meaning`, `--not-meaning`). In the prototype the costliest
  mistake was believing that a visible prompt meant the action would work.
- When you do not know whether the thing is even visible, record first (`detector record`), then label the recording:
  the contact sheet puts the highest-scoring frames first, which is where the look-alikes are.
- Calibration also checks held-out samples; a margin that exists only on the training samples shows.
- Before a detector may press anything, run it as a shadow watch during the real task and review every fire.
  A false fire becomes a negative sample; no false fire makes the detector `armed`.
- Give every acting watch an `expect` (the detector of the success state). Then "9 of 17 fires did nothing" is an
  `unconfirmed` count on the first run, with the frames to look at, not a discovery two rounds later.

## Keep it general

- Keep app-specific knowledge (prompt texts, coordinates, hints) in the task's own files and detectors, never in the kit.

- Prefer a reflex to a faster model loop whenever the needed reaction is shorter than one decide-act cycle.
