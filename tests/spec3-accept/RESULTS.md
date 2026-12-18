# SPEC-3 acceptance results (2026-12-19, isolated instance only)

Environment: isolated desktop-agent on port 18794 (DESKTOP_AGENT_DIR
`D:\strata-work\spec3-agent`, worktree build of the commits below), mock
fixture `components/spec3-mock`, driver `tests/spec3-accept/spec3_accept.py`,
all in the interactive session. The resident server (127.0.0.1:8791) was not
used for measurements. Delays per stage: uniform 20–300 ms, identical seeds
for groups A and C. Detection latency = wait-for response receipt minus the
mock's own logged publish timestamp (same PC clock). Percentiles use the
ascending ceil(p×N) rule from the shared acceptance notes.

Commits measured: b721ba9 (C1), c0f4939 (C2), 2b78215 (C3) plus the C3 fix
in the C4 commit (waitPolicy checked before `any`; AHK_WAIT_DROP_SIGNALS
test hook).

## Detection latency and 10-stage totals

| kind | group | samples | fails | latency median | latency p95 | 10-stage total median |
|---|---|---|---|---|---|---|
| windowExists | A (legacy 150 ms poll) | 400 | 0 | 66.6 ms | 154.6 ms | 2,777.9 ms |
| windowExists | C (signal) | 400 | 0 | −0.1 ms | 0.8 ms | 2,077.5 ms |
| uiaText | A (legacy 150 ms poll) | 200 | 0 | 75.4 ms | 154.4 ms | 2,796.0 ms |
| uiaText | C (signal) | 200 | 0 | 16.4 ms | 17.8 ms | 2,218.7 ms |
| windowExists | DROP (all notifications dropped) | 200 | 0 | 77.3 ms | 152.4 ms | 2,829.2 ms |

- p95 reduction vs A: window 99.5 %, UIA 88.5 % (bar: ≥50 %) — PASS.
  Against the pre-implementation practical baseline (approval-card
  detection delay median 243 ms, 2026-12-18) the signal p95 values are
  0.8 ms / 17.8 ms.
- 10-stage total median reduction: window 25.2 %, UIA 20.6 % (bar: ≥15 %) — PASS.
- False successes: 0. Every success was matched against the mock's publish
  log by the driver; a success without a publish record counted as a fail,
  and there were none. waitStats.source was "window" for all 400 window
  signal samples and "uia" for all 200 UIA samples; DROP reported "poll"
  for all 200 samples.
- Note on the window C median (−0.1 ms): the mock logs its publish time
  after `Form.Show()` returns, while WinEvent fires during the show, so the
  logged timestamp lags true visibility by ~1 ms. Read C window latency as
  "≈0–1 ms", not as a negative number. The p95 comparison is unaffected in
  kind (0.8 ms vs 154.6 ms).
- DROP (server started with AHK_WAIT_DROP_SIGNALS=1, no subscriptions at
  all): p95 152.4 ms ≤ 180 ms — PASS. The 150 ms periodic safety net alone
  detects everything, as designed.

## Stability (stableMs)

Flicker probes (window visible 15 ms, hidden, shown again 250 ms later):
stableMs=40 → success 39.9 ms after the second publish; stableMs=100 →
109.7 ms after the second publish. Early successes: 0 — PASS. waitStats for
the probes show the false observation resetting the stability clock
(fallbackChecks 1–2, checks 10–11).

## Functional checks (seqtest mode, all PASS)

- sequence step expect with waitPolicy=signal succeeds and the step report
  carries `waits.expect` = {source:"window", signals:8, checks:5,
  fallbackChecks:0, stableMs:0}.
- BAD_ARGUMENT before any side effect for: waitPolicy on the sequence
  request itself, on a choose step, on a step with neither precond nor
  expect, stableMs > timeout, unknown waitPolicy key, waitPolicy combined
  with `any`, explicit timeoutMs < 100 with a policy.
- status advertises `wait.signal.v1` in data.features.

## Not measured / not done (per spec, out of the approved scope)

- Group B (test-only 10 ms polling) and its CPU/evaluation-count comparison
  were not run; the task's acceptance list does not include them.
- No default change: waitPolicy is opt-in per request; choose is untouched;
  sequence exclusivity is kept (signal waits inside a sequence hold the
  caller's gate for the whole wait; standalone waits take the gate only
  around evaluations).
- UIA evaluation time / gate occupancy / maximum deadline overshoot were
  not separately instrumented; deadline behaviour is covered by the
  virtual-clock unit tests (WaitCoreTests, incl. post-deadline truth
  rejection and the 10,000-cycle subscription-leak check).

Raw data: `D:\strata-work\spec3-fixtures\accept-results.jsonl` on the PC
(driver JSONL, summaries inline), mock publish log alongside it.
