# SPEC-3 acceptance harness

`spec3_accept.py` runs on the PC in the interactive session and measures
SPEC-3 (waitPolicy=signal) against an **isolated** desktop-agent instance
(port 18794, `DESKTOP_AGENT_DIR=D:\strata-work\spec3-agent`) plus the
`components/spec3-mock` fixture window. It never talks to the resident
server on 8791.

Modes:

- `latency --group A|C|DROP --kind win|uia --trials N --stages 10` —
  A = legacy 150 ms polling, C = waitPolicy=signal, DROP = signal requested
  while the server runs with `AHK_WAIT_DROP_SIGNALS=1` (no subscriptions;
  the periodic safety net alone). Detection latency is computed from the
  mock's logged publish timestamps.
- `stable` — flicker probes for stableMs 40 / 100 (no early success).
- `seqtest` — functional checks: waits in sequence reports, BAD_ARGUMENT
  rejections, feature advertisement.

Results: `RESULTS.md` in this directory; raw JSONL is written to
`D:\strata-work\spec3-fixtures\accept-results.jsonl`.
