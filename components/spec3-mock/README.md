# spec3-mock

SPEC-3 acceptance fixture: a dedicated WinForms window that changes
observable state at recorded times, driven by a command file
(`--cmd <path>`, one command per line, consumed in order) and logging every
applied change with its wall-clock publish time to `--log <path>` (JSONL).

Commands: `win <delayMs> <token>`, `uia <delayMs> <token>`,
`flicker <delayMs> <token>` (visible 15 ms, hidden, shown again 250 ms
later), `chain <firstDelayMs> <gapMs> <count> <prefix>`, `reset`.

Used only by `tests/spec3-accept/spec3_accept.py` against an isolated
desktop-agent instance. Never point it at real applications.
