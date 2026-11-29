# voicevox-harness — drive VOICEVOX without its GUI

A tool that synthesizes Japanese speech by calling the VOICEVOX engine API (`http://127.0.0.1:50021`) directly. Everything the GUI editor edits (accent phrases, per-mora pitch and length) is a number in the AudioQuery JSON, so through the API an agent can handle it exactly, with no coordinate clicking.

## Why the API and not the GUI (learned in real operation)

- The per-mora sliders of the VOICEVOX editor (Electron) do not accept synthetic input (drag / wheel / keys), so an agent could not overwrite their values.
- A click near the accent graph can hit the toggle that joins or splits accent phrases, which risks unintended edits.
- An agent cannot hear, so instead of listening it **measures the fundamental frequency (F0) of the output WAV and checks the rise/fall of each phrase**.

## How it works

1. If the engine is not running, start it automatically (the `run.exe` bundled with the editor).
2. Split the text into sentences, get the accent/pitch plan with `audio_query`, and print it.
3. Synthesize with the engine's own prosody (**pitch is not rewritten by default**. An automatic rule that raised the end of every question was judged "unnatural" in listening A/B tests in real use, so it was demoted to a weak correction applied only when `-Rules` is given).
4. Measure F0 in the output WAV and report each phrase's first/last pitch and trend (RISE / fall / flat).

## Usage

Requirements: VOICEVOX installed. Python 3 (needs numpy + soundfile).

```powershell
# Placement (example)
#   put vv_harness.py and vv-say.ps1 in the same folder
#   create a .venv in that folder, or point VV_PYTHON at a Python

.\vv-say.ps1 -Text "はじめまして。私の声、聞こえてますか？" -Speaker 10
# → plan and verification report on stdout, then VV_OK <wav path> on the last line
```

- The input text is Japanese (this one means "Nice to meet you. Can you hear my voice?").
- `-Speaker` is a VOICEVOX style ID (e.g. 10 = Amahare Hau, normal).
- `-TextFile` passes the text from a UTF-8 file instead (avoids shell encoding problems).
- Judge success by the last-line marker `VV_OK` / `VV_FAILED <reason>`.

## Real use

This harness was used in production to add narration, matched to the captions, to a demo video of an AI agent operating a CAD app (SolidCraft). Recording, speech generation and video compositing were all done by the agent. The project site's "Examples" section shows it with screenshots.
