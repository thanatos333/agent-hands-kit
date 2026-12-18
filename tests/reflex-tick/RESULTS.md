# Local Windows capture measurements

## Watch bookkeeping and verification readback

Ryzen 5 5600X, RTX 3090, 64 GB, .NET 10 Release x64. All probes ran locally.
The `--watch-buffers` replay compares the bookkeeping at checkpoint
`9573293` with thread-local collection reuse. After 10,000 warmups, 100,000
iterations with one registration went from 928 to 0 managed bytes per tick.
Eight registrations sharing four detectors went from 1,232 to 0. These
figures cover snapshotting, deduplication, score storage and frame container
management. Excluded costs include image data, detectors, events and input.

The separate live probe used `--early-lead` and 500 updates per run,
alternating the order of baseline and `--prefetch`. Both variants check the
same CPU and GPU observations. The combined loop begins after acquisition.
Process CPU covers the whole probe including rendering and duplicate frames.

| Marker pace | Queued crop | Acquired | Process CPU ms/update | Loop p95 ms | Over 5 ms |
| --- | --- | ---: | ---: | ---: | ---: |
| 60 Hz | no | 796 | 3.906 | 3.946 | 1 |
| 60 Hz | yes | 721 | 3.062 | 2.366 | 0 |
| Unrestricted | yes | 501 | 1.281 | 0.691 | 0 |
| Unrestricted | no | 501 | 1.625 | 1.256 | 0 |
| 60 Hz | yes | 860 | 3.000 | 2.462 | 0 |
| 60 Hz | no | 718 | 3.812 | 3.176 | 0 |

The slowest baseline took 5.849 ms, including 4.202 ms copying and 1.598 ms
in the GPU phase. Queuing the copy moves its wait into the GPU phase.
All runs had zero ID mismatches and zero moves while stopped. All 42 returns
were verified. The probe requests both paths on every update. Normal watches
only prefetch for a known verification, so these results apply to that work
and do not predict steady-state speedup or end-to-end input latency.

The live timing runs above preceded the watcher collection changes. A
subsequent probe found another window covering the marker. All 16 bits
were readable in the window DC while GDI and DXGI could not decode them
on the desktop. The test now raises only its own non-activating window
once and verifies its marker before timing. After this fix, the combined
loop p95 with prefetch and early prediction was 0.760 ms unrestricted
and 2.051 ms at 60 Hz. All 2,840 ID checks and 14 returns passed.
A separate `--resources`
check compared five 160×72 crops against one 320×72 DXGI region after a
GPU dispatch, with all 57,600 pixels matching. Uniform regions report a
skip because shifted crops would be indistinguishable.

## Large CPU tracking regions

`--cpu-regions` times 400 calls to ColorTrack.Measure after 12 warmups on
each synthetic 1920×1080 BGRA frame. The green square touches the bottom
and right borders. Each call checks both centroid and fraction. Times
exclude capture and bitmap locking. Both paths allocated zero managed
bytes per call after warmup.

| Side (px) | Baseline p50 / p95 ms | Packed points with overflow fallback p50 / p95 ms |
| --- | --- | --- |
| 0 | 0.218 / 0.354 | 0.170 / 0.283 |
| 9 | 0.283 / 0.450 | 0.174 / 0.283 |
| 64 | 0.304 / 0.460 | 0.210 / 0.321 |
| 65 | 0.306 / 0.559 | 0.293 / 0.514 |
| 256 | 0.548 / 0.837 | 0.524 / 0.886 |

These are individual runs. A compact marker now needs a 16 KiB coordinate
buffer and a mask covering just the marker. Overflow still requires a
full mask. The 256 px case showed a higher p95, so these measurements
support the optimization primarily for sparse frames.

In the separate `--resources` 9×9 bitmap test, the managed heap snapshot
after CPU tracking fell from 2.68 to 0.70 MiB. The final working set was
44.41 MiB. The subsequent GPU count and track stage used 31.46 MiB local.
On the final build, `--gpu-track` matched 1,280 CPU/GPU results across four
sizes and recovered 20/20 times in the deadline stress test. The two
500-frame `--early-lead --prefetch` runs had a combined loop p95 of 1.117 ms
unrestricted and 1.884 ms at 60 Hz. No sample exceeded 5 ms, all 14 returns
passed and all 2,840 ID checks matched. This loop excludes desktop input.

## Object assignment and restart latency

Ryzen 5 5600X, RTX 3090, Release x64. The `--association` microbenchmark
warms up 1,000 updates, then times 10,000 updates at simulated 5 ms intervals.
The objects are stationary and separated. Setup includes the first update.

| Objects | Setup bytes before → after | Mean µs/update before → after |
| --- | --- | --- |
| 3 | 28,232 → 1,544 | 2.195 → 2.264 |
| 8 | 30,512 → 3,824 | 23.797 → 3.730 |

Both versions allocated zero managed bytes during the measured updates.
These are individual runs. The three-object case shows no speed gain.
Each group avoids two persistent tables. Conflicting choices still use the
exact assignment algorithm, with up to 4 KiB of temporary stack space for
the rolling cost row and signed choices. All 972 seeded reference cases
matched the original full-table result, including ties and reserved columns.

The 320×72 live crossing probe uses three independent controllers.
The following measurements compare three-frame confirmation with two-frame
confirmation plus early prediction. Each run has 500 frames, seven returns
and 21 restart samples. Values are p95 horizontal error in pixels. Pending
and presented samples are classified using the command stamped on the
visible marker. Pending error includes motion accumulated during the stop.

| Pace | Confirmation | Restart | Pending | Presented | Steady | Combined loop p95 ms |
| --- | --- | --- | --- | --- | --- | --- |
| Unrestricted | 3 | 20 | 20 | 4 | 5 | 1.459 |
| Unrestricted | 2 + early | 16 | 16 | 4 | 5 | 1.048 |
| Unrestricted | 2 + early | 16 | 16 | 4 | 4 | 1.332 |
| 60 Hz | 3 | 20 | 20 | 1 | 1 | 2.534 |
| 60 Hz | 2 + early | 16 | 16 | 1 | 1 | 3.205 |
| 60 Hz | 2 + early | 16 | 16 | 1 | 1 | 2.955 |

All 42 returns were verified with zero idle moves and zero ID mismatches.
An earlier unrestricted two-frame run without early prediction gave 8 px
presented p95 (9 observations). Small samples and display scheduling limit
the comparison. Confirming sooner shortens the wait, while early prediction
affects only the correction after it is visible. Keep three observations as
the default. No desktop input was sent.

After exposing the option as `--early-lead`, another 500 frames at each
pace confirmed 16 px restart p95 and all 14 returns with no ID mismatch or
idle movement. Combined loop p95 was 1.268 ms unrestricted and 4.005 ms at
60 Hz. Respectively 1 and 10 frames exceeded 5 ms. Steady p95 was 8 and
4 px. These runs include marker reads, CPU/GPU comparison and verification.
They do not establish a hard deadline or measure delivery to a game.

## Resource cost of color tracking

2026-12-17 JST, Ryzen 5 5600X, RTX 3090, 64 GB, Release x64.
Two fresh processes per version using `--resources`, 12 warmups per stage.
The baseline is the local implementation immediately before direct bitmap
reads, span-based color parsing, AVX2 comparison and shared GPU input.

| Metric | Before (runs 1 / 2) | After (runs 1 / 2) |
| --- | --- | --- |
| CPU tracking, process CPU ms/frame | 3.750 / 3.542 | 0.312 / 0.312 |
| CPU tracking, elapsed p95 ms | 4.677 / 4.559 | 0.432 / 0.451 |
| CPU tracking, working set MiB | 56.35 / 56.05 | 45.96 / 45.95 |
| CPU tracking, managed B/frame | 184 / 184 | 48 / 48 |
| GPU count only, local MiB | 31.45 / 31.45 | 31.45 / 31.45 |
| GPU track + count, local MiB | 39.46 / 39.46 | 31.46 / 31.46 |
| GPU track + count, managed B/pair | 272 / 272 | 0 / 0 |
| GPU track + count, elapsed p95 ms | 0.482 / 0.446 | 0.462 / 0.614 |

CPU runs used 300 scans of a sparse 9×9 marker in a 1920×1080 bitmap.
GPU stages used 150 iterations on one acquired 1920×1080 desktop region
per process. Desktop contents can vary across processes. Both paths check
scores. Managed allocations cover the calling thread. CPU time has coarse
OS resolution. Memory figures are snapshots, not peaks. DXGI reports
process usage on the primary adapter. After switching to 320×72 the shared
texture can shrink after 32 small uses, but reported local usage remained
31.59 MiB and only reached zero after disposal. GPU p95 varied, so no GPU
speedup is claimed. These measurements exclude acquisition and input and
do not establish game performance, GPU utilization or resident server costs.

Regression checks passed with AVX2 enabled and disabled, including 72
width/tolerance combinations against a scalar reference. In a separate
live `--multi` run, 500 frames with seven crossings gave 1,413 matching
CPU/GPU observations and zero mismatches. The three-target loop took
1.160 ms at p95. Adaptive position error reached 16 px at p95 versus
12 px for direct observations. Of 29 adaptive errors at least 12 px,
17 occurred within the first three samples after following began or resumed.
Track restart precision separately when evaluating future optimizations.

## Initial capture measurements

2026-12-17 JST, Ryzen 5 5600X, RTX 3090, 64 GB, .NET 10 Release x64.
See [build and run instructions](../../components/desktop-agent/README.md#experimental-dxgi-capture-for-shadow-watches-windows-x64).
Baseline branch tip was 3530b39. These are short samples of an uncontrolled interactive desktop.
All runs used one 520×170 color detector. No inputs were sent.

| Final run | Result |
| --- | --- |
| Synthetic color score | p50 0.144 ms, p95 0.204 ms, 184 managed bytes/op |
| GDI uncapped | 168.4 loops/s, capture p50 5.641 ms, p95 6.886 ms |
| GDI periodic, 10 ms | 90.4 loops/s |
| GDI periodic, simulated 4 ms | 153.2 loops/s |
| DXGI acquisition over 5 s | 550 desktop images, 109.7 updates/s |
| DXGI copy | p50 0.418 ms, p95 1.146 ms |
| DXGI copy and score | p50 0.519 ms, p95 1.241 ms, p99 2.662 ms |
| Shadow capture simulation, 4 ms | 978 ticks, 399 DXGI images, 1 GDI crop, 578 skipped, 0 backend errors |
| Shadow rates | 195.5 ticks/s, 79.9 scores/s |

The initial hybrid loop used GDI whenever DXGI supplied no image. It ran at 142.6 ticks/s
with 341 GDI crops in 714 ticks. The edge-only change skips redundant evaluations.
The desktop changed at different rates in these runs, so the difference is not a controlled
speedup. DXGI timing starts after AcquireNextFrame returns. The shadow simulation runs
separately and excludes anchor lookup, watch handling, event persistence and input.
This first measurement did not establish unique-frame throughput or input latency.

## Controlled marker, 170 Hz primary display

Same machine and Release build, 2026-12-17. Run with `--probe`. Each phase uses
250 ms warmup and approximately 3 seconds of observation. The producer draws a
Gray-coded marker and calls DwmFlush. The reader scores one 520×170 crop and
decodes its marker after the score timestamp. No frames are saved.

| Phase | Ticks | Unique IDs | IDs/s | Gaps | Repeats | Submit to score p50 / p95 (ms) | Copy and score p95 (ms) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 4 ms periodic | 602 | 509 | 169.5 | 1 | 0 | 7.68 / 10.12 | 1.19 |
| DXGI events | 511 | 511 | 170.2 | 0 | 0 | 6.97 / 8.06 | 1.92 |
| DXGI events | 511 | 511 | 170.2 | 0 | 0 | 7.06 / 8.10 | 2.00 |
| 4 ms periodic | 606 | 506 | 168.5 | 3 | 1 | 8.04 / 10.61 | 1.91 |

No invalid markers. The first phase logged one GDI fallback including warmup.
The remaining phases had none. Gaps count missing submitted IDs between the first
and last observed IDs. The compositor can coalesce submissions. Phase boundaries
and timer resolution can put the short-run rate slightly above nominal refresh.
Submit time is taken immediately before drawing. Copy timing begins after the
acquisition call returns. The event path reduced submission-to-score p95 in both
comparisons, while copy-and-score p95 increased. This harness excludes the rest
of the server, game rendering and input dispatch. It cannot verify a 5 ms input
deadline or performance on a 240 Hz display.

## Resident scheduling and UI callback probe

Two event-paced runs of `--dispatch` on the same 170 Hz desktop. For each unique
marker the scoring thread scheduled one immediate step. The worker checked STOP,
the test process's lease and desktop lock, then called BeginInvoke on the marker
window. The window is non-activating, so the probe does not bind foreground focus.
Times begin after DXGI acquisition and include the crop, score and marker decode.

| Run | Queued and received | Queue p50 / p95 / p99 (ms) | Queue over 5 ms | UI callback p95 (ms) |
| --- | ---: | ---: | ---: | ---: |
| 1 | 510 | 0.740 / 1.337 / 1.545 | 1 | 6.701 |
| 2 | 511 | 1.297 / 2.173 / 2.498 | 0 | 6.653 |

No superseded plans, missing IDs, duplicates or invalid markers. The first run
logged one GDI fallback including warmup. The UI thread pumps messages between
compositor flushes. Queue completion and actual UI processing are distinct.
This probe never calls SendInput or operates a game.

## Closed-loop marker tracking

Local `--track` run on the 170 Hz primary display. A 320×72 window renders a
green square moving horizontally on a sine wave and two followers. Each update
reads all three positions from one crop, limits each correction to 12 pixels
and measures absolute horizontal error from the displayed positions. The first
500 ms are excluded from the error distribution. Both followers start at the
same point and share all observations.

| Control target | Mean error | p95 error |
| --- | ---: | ---: |
| Current position | 5.84 px | 8 px |
| 10 ms forecast | 1.98 px | 2 px |

961 visible samples, 60 hidden frames, four clean reacquisitions, zero invalid
observations and one GDI fallback. Acquisition return to both updated control
values took 1.828 ms at p95. This excludes the next repaint and OS input.
The result covers one trajectory and target size. It does not establish
performance on arbitrary objects, game footage or abrupt direction changes.
The separate synthetic 520×170 single-marker benchmark measured 0.105 ms
median and 0.202 ms p95 for color scoring plus connected component extraction.

## Local recovery program

The `--recover` probe alternates hiding the target and adding a second identical
region. Both followers require three valid observations, use a one-pixel deadband
and share the same step limit within a phase. Both stop during loss. The two
phases run sequentially so their GPU loads and target positions can differ.
Final run on the 170 Hz desktop, 901 visible timing samples per phase:

| Step cap | Hidden / ambiguous | Resumed | First clear to resume mean / max | Direct mean / p95 error | 10 ms forecast mean / p95 error | Acquire to correction p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 12 px | 60 / 60 | 8 | 12.21 / 12.46 ms | 8.65 / 39 px | 4.81 / 36 px | 0.615 ms |
| 24 px | 59 / 75 | 9 | 12.83 / 13.52 ms | 6.88 / 17 px | 3.01 / 13 px | 2.003 ms |

All 254 unavailable or ambiguous observations suppressed movement. The timing
samples include recovery transients. No measured correction exceeded 5 ms in
this run. The first phase used one GDI fallback. GPU utilization sampled
afterward was 7%. These figures exclude repaint and actual input.

An earlier run with the same limits had 309/596 and 294/614 corrections over
5 ms. Acquisition-to-crop p95 was 10.594 and 12.823 ms. Subsequent processing
p95 was 0.185 and 0.177 ms. GPU utilization sampled near the end was 99%.
The predictor now timestamps DXGI observations before readback. This corrects
age accounting but does not eliminate readback stalls. GPU load was uncontrolled
and the difference between runs cannot be attributed to that code change.

## Asynchronous staging experiment

`--pipeline`, 170 Hz desktop, 520×170 color score, 250 ms warmup then three
seconds per phase. Each phase opened its own duplication session. Latency starts
at acquisition of the scored image and includes waiting for any later tick.

| Phase | Unique IDs | IDs/s | Gaps | Duplicates | Acquire to score p95 | Over 5 ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Synchronous | 510 | 169.7 | 1 | 0 | 1.36 ms | 0 |
| Three slots | 509 | 169.6 | 0 | 0 | 2.51 ms | 0 |
| Three slots | 510 | 169.9 | 0 | 0 | 2.65 ms | 2 |
| Synchronous | 511 | 170.0 | 0 | 0 | 0.99 ms | 0 |

Each phase reported one GDI fallback including warmup. In the async phases
there were no queue drops, full queues or Map deferrals to a later tick.
The first fence implementation deferred almost every Map and measured p95
4.03 and 3.60 ms. Yielding and retrying once reduced that overhead. The
synchronous path still won on latency, so asynchronous readback is opt-in.

The offline stress test submitted 500 simulated frame opportunities at 4 ms
intervals with 8 ms transfers and bursts of 29 ms stalls. It delivered 299
fresh frames, discarded 76 completions and skipped 125 full-queue submissions.
No timestamp regression or frame aged 16 ms or more was accepted. This tests
queue policy only. The live comparison did not reproduce sustained GPU saturation.

## GPU color reduction and automatic selection

Local `--gpu-color` run with the 170 Hz marker window. CPU and GPU evaluated
the same DXGI frame 220 times per size. Each pair alternated which path ran
first. Timings cover only the first path after 20 warmup frames, giving 100
timings per method and size. Cases include asymmetric RGB channels, exact
matches, inclusive tolerance boundaries, full matches and non-multiple-of-16
dimensions. All 1,100 fractions matched exactly.

| Region | CPU crop and score p50 / p95 (ms) | GPU count and readback p50 / p95 (ms) |
| --- | ---: | ---: |
| 127×71 | 0.314 / 0.425 | 0.294 / 0.344 |
| 520×170 | 0.513 / 0.684 | 0.273 / 0.343 |
| 960×540 | 1.807 / 2.638 | 0.742 / 1.194 |
| 1280×720 | 3.097 / 3.897 | 0.857 / 1.579 |
| 1920×1080 | 6.446 / 9.360 | 0.880 / 1.578 |

The automatic selector at 1280×720 ended in GPU mode after 360 observations.
It used 342 GPU scores and 21 CPU scores including three cross-checks, avoiding
339 crop transfers in the decision path. Two rising edges kept review crops.
Decision p50 / p95 was 0.866 / 2.357 ms. The harness also checked all 360
decisions against CPU outside the timer with zero mismatches. The benchmark
excludes waiting for a desktop update, saving review images and input dispatch.
These results do not establish latency under sustained GPU saturation.

## GPU point extraction and CPU component labeling

Local `--gpu-track` run on the 170 Hz desktop. The shader returned matching
coordinates. CPU labeling recovered the largest unambiguous four-connected
component. The reference path read the full BGRA crop. For each region,
320 same-frame comparisons included 20 warmups, then 150 first-path timings
per method in alternating order. Fractions, presence, area and centroid agreed
on all 1,280 comparisons. The test also checked a 64×64 full mask at the
4,096-point limit and a 65×64 full mask that must request CPU fallback.

| Region | CPU p50 / p95 (ms) | GPU-assisted p50 / p95 (ms) |
| --- | ---: | ---: |
| 320×72 | 0.426 / 0.643 | 0.348 / 0.718 |
| 520×170 | 0.740 / 1.783 | 0.647 / 1.566 |
| 1280×720 | 1.999 / 2.797 | 0.585 / 0.845 |
| 1920×1080 | 4.879 / 6.488 | 0.866 / 1.168 |

The automatic 1280×720 follow probe evaluated 400 acquired frames. It used
382 GPU scores and 22 CPU scores including four checks. It avoided 378 full
crops on the decision path. The independent CPU comparison outside the timer
agreed on every observation. The controller returned zero correction for
42 missing or unresolved observations and recovered three times. Three rising
edges retained their review crops in memory. Acquisition return to correction
p50 / p95 was 0.584 / 2.564 ms, with zero samples above 5 ms. The timing
excludes desktop acquisition, review persistence, input dispatch and the
reference pass. This test does not establish game performance under GPU load.

## Multiple-object association

The 170 Hz `--multi` probe captured a 320×72 test window containing three
same-color squares. Two moved through one another on a shared row while
the third periodically disappeared. Across 500 distinct marker frames and
seven crossings, all 1,413 checked IDs matched. Frames where the two squares
touched or overlapped were excluded from identity checks. Identity was
checked again after separation. Acquisition return through crop, marker decode,
component labeling and association took 1.238 ms at p95 in the final run.
Snapshot serialization and identity assertions were outside the timer.
This is a controlled trajectory, not a result for arbitrary game objects.

## Foreground game window

Genshin Impact 7.2.0 displayed a mandatory update notice before login.
The read-only `--observe-window` run sampled a 1280×720 region inside the
2560×1440 client. In five seconds DXGI returned 304 desktop updates (60.6/s).
Near-white pixel fractions changed six times. All 31 same-frame CPU checks
matched the GPU result. Acquisition return through the foreground check and
color score took 0.510 / 0.645 / 0.771 ms at p50 / p95 / p99. No sample
exceeded 5 ms. This covers only the update screen. It measures neither
gameplay FPS nor action latency, object association or control during play.

## Live F24 input

Windows, Ryzen 5 5600X, RTX 3090, 64 GB, 170 Hz primary display.
Local Release x64 run with explicit user authorization for 60 F24 presses.
The installed 1.7.2 server provided the lease. The probe used its own build
of PlanScheduler, the runtime gates and DesktopOps.KeyDown/KeyUp. It read a
unique Gray-coded marker from a 320×72 region before scheduling each 10 ms
press. The receiving window changed the marker on key-down. Each trial required
the corresponding visual acknowledgement and key-up before continuing.

| Capture | n | Send p50 | Send p95 | Send max | Within 5 ms | Receive p95 | Visible acknowledgement p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| GDI | 30 | 0.748 ms | 1.160 ms | 7.112 ms | 29/30 | 3.205 ms | 11.194 ms |
| DXGI | 30 | 1.299 ms | 1.597 ms | 1.674 ms | 30/30 | 3.393 ms | 12.553 ms |

All times start at successful acquisition of the stimulus image. For GDI this
is after the CPU bitmap copy. For DXGI this is after AcquireNextFrame and
before GPU readback. The different starting points preclude a direct comparison
of full capture cost. Send ends just after SendInput succeeds. Receive ends at
the window's key-down handler. Visible acknowledgement ends when the new
marker is decoded in a subsequent capture. It includes repaint and recapture,
and is not physical display latency. Percentiles use nearest ranks.

The run ended with `F24 attempted=60 received=60 released=60` and
`INPUT_PROBE_OK`. The lease was independently confirmed free via MCP.
GDI ran first with no warm-up presses. The outlier's cause was not isolated.
The test excludes pretrial lease checks, waiting for the initial stimulus,
detector calibration, review persistence and game processing. Trials were
serialized with a 30 ms pause after each acknowledgement and release.
The result does not establish sustained 170 Hz input or a worst-case 5 ms
guarantee. The prior callback probe is a separate measurement.

## Multiple object tracking on the live desktop

On the 170 Hz display, the 320×72 crossing probe compared all 500 GPU
candidate lists, single components and color scores against CPU results.
All matched. Across seven crossings there were zero ID mismatches in
1,417 checks outside the touching interval. This is a controlled marker
test with three objects, including intermittent disappearance.

GPU point extraction through association took 0.126 / 0.254 / 0.359 ms
at p50 / p95 / p99. It ran after the CPU reference on the same frame.
The CPU path took 0.679 ms at p95 including readback and frame decoding.
The timing boundaries and ordering differ, so these results do not measure
a speedup ratio.

### Distant markers

Two equal squares at opposite corners of 2560×1440, shuffled before
each of 500 timed calls after 50 warm-ups. Median CPU labeling times
for 128 and 1,152 GPU-format points were 0.205 and 0.126 ms using a
bounding mask, then 0.015 and 0.086 ms using sorted points. The 3,872
point case retained the mask and varied from 0.125 to 0.242 ms across
runs. These are separate runs during game file verification, with
substantial system load variation. They exclude capture and GPU transfer.
Randomized tests compare both labelers with the full CPU pixel path.

## Genshin Impact 7.3.0 field observation

Two five-second trials with the game in front at 2560×1440. The DXGI
probe counted near-white pixels (tolerance 12) in the center 1280×720.
Each row includes 31 successful CPU cross-checks on the same frames.
Times in ms are nearest-rank p50 / p95 / p99.

| Trial | Updates/s | Acquire return to score | DXGI present to score | Above 5 ms (acquire / present) | Extra accumulated updates after first |
|---|---:|---|---|---|---:|
| Stationary | 60.4 | 0.547 / 0.851 / 1.205 | 0.620 / 0.938 / 1.462 | 1 / 2 | 1 |
| Second field trial | 60.5 | 0.571 / 0.829 / 1.472 | 0.648 / 0.939 / 1.573 | 1 / 2 | 0 |

Both trials obtained 303 desktop updates. The same probe on HoYoPlay
during download recorded 844 updates in five seconds (168.7 Hz).
Desktop updates are not game FPS. Scoring includes the foreground check
and excludes CPU validation and input. This tests a color statistic,
not detection of game objects or autonomous navigation.

The installed agent independently ran two foreground-guarded plans via
MCP (D for 180 ms, then A for 150 ms). Visual checks showed movement
and a stationary character after each plan. No held keys or abort events
remained. The second plan was requested concurrently with the second
probe without synchronized timestamps. No game input latency was inferred.

## Following one of three markers

The 170 Hz desktop probe (`--multi`) now renders two feedback markers.
Both select one green object near (280,28) and use its assigned ID after
selection. Each update uses the measured horizontal position of its own
marker. The comparison uses zero lead and a 10 ms lead. At full overlap
the first implementation issued a correction. After suppressing contested
observations, an offline regression verifies stop and reconfirmation.

One subsequent live run failed after printing the timing summary. The
failure did not reproduce on immediate retry. First-mismatch diagnostics
were added. Four consecutive runs with those diagnostics gave these results:

| Run | Following frames | Zero lead median / p95 px | 10 ms median / p95 px | Dual loop p95 ms |
|---|---:|---:|---:|---:|
| 1 | 451 | 8 / 20 | 1 / 17 | 1.057 |
| 2 | 453 | 8 / 16 | 1 / 17 | 2.008 |
| 3 | 452 | 8 / 16 | 1 / 15 | 1.299 |
| 4 | 452 | 8 / 16 | 1 / 15 | 1.064 |

Each run captured 500 frames, stopped on all 21 touching frames, and
passed 1,413 identity checks outside contact. The errors compare visible
positions on frames in the following state, including the first frame after
reconfirmation. Prediction improved the median but did not reliably improve
p95. The loop timer starts after DXGI acquisition and ends at the in-process
marker command, including CPU reference and GPU checks for both paths.
No sample exceeded 5 ms in these four runs, but earlier trials had outliers.
This excludes repaint, OS input and game processing. The intermittent
failure remains unexplained.

## Adaptive prediction and uneven delivery

The updated test adds a third marker using `follow.leadFrames`. The
application supplies a frame count. The controller measures recent intervals
and observation age, then caps the horizon at `trackMs`. A 60 Hz paced
window uses one frame, while unrestricted draws on the 170 Hz display use
two. Both use a 30 ms cap. Each run measures 500 distinct marker frames.
The slow test shortens the third marker's absence to two frames so that its
ID does not routinely expire. No OS input is generated.

In an initial paced run, two IDs exchanged sides at x=168 and x=152 before
the markers merged. The captured positions alone cannot establish the
timing cause. A deterministic replay with 3 ms then 29 ms between updates
reproduced that exact exchange with single-interval velocity. The regression
test now checks the approach, full overlap and separation. Matching uses
two intervals during continuing motion and one after a pause or reversal.

### Offline simulation

The fixed 10 ms and adaptive two-frame controllers receive the same
sinusoidal motion, periodic skipped samples, interval jitter and 0.5 ms
processing delay. Commands become visible two observations later. The
adaptive cap is 40 ms. Each row uses 1,000 samples after 20 warm-up frames.
These are simulated rates and do not demonstrate capture throughput.

| Simulated Hz | Fixed median / p95 px | Adaptive median / p95 px |
|---:|---:|---:|
| 60 | 7 / 11 | 1 / 3 |
| 120 | 2 / 4 | 1 / 2 |
| 170 | 1 / 2 | 1 / 2 |
| 240 | 1 / 1 | 1 / 1 |

### Live window after velocity smoothing

| Mode / run | Following frames | Fixed median / p95 px | Adaptive median / p95 px | Three controllers p95 ms | Over 5 ms |
|---|---:|---:|---:|---:|---:|
| Paced 1 | 463 | 2 / 6 | 0 / 3 | 3.263 | 1 |
| Paced 2 | 463 | 2 / 6 | 0 / 1 | 3.827 | 1 |
| Paced 3 | 463 | 2 / 6 | 0 / 1 | 3.171 | 2 |
| Paced 4 | 463 | 2 / 6 | 1 / 1 | 3.789 | 1 |
| Unrestricted 1 | 455 | 1 / 15 | 1 / 16 | 1.388 | 1 |
| Unrestricted 2 | 450 | 1 / 16 | 1 / 16 | 1.422 | 0 |
| Unrestricted 3 | 452 | 1 / 16 | 1 / 16 | 1.446 | 0 |

Paced runs measured 59.7–60.0 marker updates/s. The zero-lead reference
had median / p95 errors of 4 / 4 px paced and 8 / 16 px unrestricted.
Across 3,500 frames the test counted 9,947 correct identity checks outside
contact and stopped on 147 touching frames. Of adaptive errors of at least
12 px, 40/41 paced and 51/92 unrestricted occurred within the first three
following observations after initial acquisition or recovery.

The combined timer starts after acquisition and includes the CPU and GPU
checks, all three controllers and writing the in-process marker commands.
It excludes repaint and OS input. Adaptive prediction remains opt-in given
the mixed results on the unrestricted test.

## Pointer takeover and feedback visibility

See the [product comparison](COMPARISON.ja.md) for the design motivation.
The scheduler test changes a simulated cursor position after the down callback
and measures through the release callback on the resident worker. Each
30-trial run requests the same 1 ms timer resolution as the server.
With an 8 ms polling interval, p50/p95 were 7.52/9.99 ms. With a 2 ms
interval they were 1.01/3.96 ms and 1.51/3.99 ms in two runs. These
isolated measurements exclude real cursor sampling, desktop access checks,
OS key delivery and application response. Guard tests cover a delayed start,
a simultaneous hold, loss of cursor access, and replacing a guarded plan.

The three marker positions now share a single immutable command. For each
decoded frame the probe checks the observed centroids against the command
used to paint that frame. Presentation time comes from DXGI LastPresentTime.
Only the first observed presentation of each command counts. Overwritten or
unobserved commands have no acknowledgement timing. This measures the local
marker window, not physical display, game input or model latency.

| Run | Adaptive reacquisition p50/p95 px | Steady p50/p95 px | Command to present p50/p95 ms | Acknowledged | Combined loop p95 ms | Over 5 ms |
|---|---:|---:|---:|---:|---:|---:|
| 60 Hz 1 | 0/20 | 0/1 | 15.76/16.98 | 497 | 2.749 | 2 |
| 60 Hz 2 | 1/20 | 1/1 | 15.04/17.07 | 496 | 3.393 | 1 |
| Unrestricted 1 | 15/24 | 1/8 | 10.80/12.30 | 491 | 1.338 | 1 |
| Unrestricted 2 | 15/24 | 1/8 | 10.68/12.37 | 493 | 1.434 | 2 |

Each run used 500 distinct marker frames. All 5,684 identity checks passed.
Reacquisition covers the first three following observations after each
of seven returns, including positions still visible before the new correction
takes effect. Initial acquisition is separate. The first three errors were
72, 44 and 16 px paced, and 76, 80 and 60 px unrestricted.

## Reacquisition and verified alignment

The previous probe added zero to a delayed observed position during loss,
which could overwrite a more recent absolute marker command. One unrestricted
500-frame run counted 35 changes to the adaptive command while not following.
The probe now holds the previous command during loss and confirmation.
The production shadow controller continues to emit no desktop input.

Four 500-frame runs after the correction recorded zero such changes on
any of the three markers. All 28 reacquisitions reached two consecutive
observations within 2 px. Time starts at the first following sample after
reconfirmation, excluding occlusion and confirmation time. Each row has
seven returns, so the nearest-rank p95 time is the slowest one.

| Run | Alignment p50/p95 ms | First three samples after return p95 px | Steady p95 px | Combined loop over 5 ms |
|---|---:|---:|---:|---:|
| 60 Hz 1 | 33.94 / 34.97 | 20 | 1 | 1 |
| 60 Hz 2 | 35.26 / 35.89 | 20 | 1 | 1 |
| Unrestricted 1 | 29.66 / 41.10 | 20 | 8 | 2 |
| Unrestricted 2 | 29.18 / 29.71 | 20 | 8 | 1 |

### Preparation and late observations

Two unprepared runs spent 3.089 and 3.244 ms on first-frame GPU scoring
and association. Seven runs with the synthetic pixel self-check took
3.390–13.992 ms to prepare, then 0.571–1.195 ms for the same GPU phase.
These are separate runs with variable load. Preparation shifts startup work
and does not guarantee a lower total. A later frame in one prepared run
took 26.082 ms, including 20.555 ms in the GPU phase.

The last two runs also evaluate a separate shadow controller with a 5 ms
age limit against the same observations. The paced run rejected 0/500 and
the unrestricted run rejected 1/500. The rejected sample produced no
correction. The unrestricted first frame took 7.997 ms, including 5.806 ms
between readback and GPU scoring (decode, CPU reference and association).
Combined processing p95 was 2.167 ms paced and 1.125 ms unrestricted.
All measurements end before OS input. The marker readbacks still use the
original three controllers so the extra check cannot conceal slow frames.

## GPU wait limits and local stages

The first nonblocking implementation missed all 18 GPU attempts because
the staging buffer still reported busy after GPU completion. The revised
opt-in path waits for the fence and yields between up to 128 nonblocking
retries within the remaining time. The deadline applies to the wait, not
to all driver calls. An expired observation is discarded. No new detector
edge is synthesized, and the next usable GPU result is CPU-checked.

In one sequential 1280×720 comparison on the 170 Hz display, the normal
path took 0.573/2.385 ms and the bounded path took 0.580/2.354 ms
(p50/p95, 400 CPU-verified results each, no skips). An earlier trial had
p95 of 2.722 and 2.858 ms respectively. No consistent speedup was observed.
In a separate stress test the 50 microsecond deadline discarded all 20
dense submissions. All 20 subsequent sparse reads matched CPU scoring.
The offline suite also tests selection with repeated timeouts, temporary
CPU routing, and GPU resampling.

After the repeated-timeout policy change, the same 400+400 comparison
gave 0.577/2.319 ms normal and 0.651/2.312 ms bounded, with no skipped
or over-5 ms decisions. The stress test again rejected 20 and verified 20.

The local two-stage controller approached within 12 pixels for 8 ms at a
24 px step cap, then verified 2 pixels for 8 ms at a 12 px step cap.
The three visible feedback markers and a separate age-limited shadow
controller shared the same 320×72 observation. No desktop input was sent.
These runs use direct CPU/GPU comparison, separate from the bounded wait test.

| Run | Adaptive steady p95 px | Combined loop p95 ms | Over 5 ms | ID checks | Verified returns |
|---|---:|---:|---:|---:|---:|
| 60 Hz 1 | 1 | 2.520 | 0 | 1427 | 7/7 |
| 60 Hz 2 | 1 | 2.057 | 1 | 1427 | 7/7 |
| Unrestricted 1 | 8 | 1.100 | 1 | 1413 | 7/7 |
| Unrestricted 2 | 8 | 1.164 | 1 | 1413 | 7/7 |

All 5,680 identity checks outside contact passed. No marker command changed
while stopped. Every observed completion was within the final 2 px radius.
The slowest frames in the three runs with overruns spent 5.529–5.873 ms
between readback and GPU scoring, including decoding and CPU association.

## CPU tracking spikes

The 320×72 multi-object test now splits CPU time into marker decoding,
color scoring and object association. Three unrestricted 500-frame runs
had one over-5 ms frame each. At the slowest samples of the first two runs
color scoring took 7.455 and 7.173 ms. In the third run the verification
phase took 7.267 ms. The outliers occurred at sample 69, 73 and 69.

With `AggressiveOptimization` on the two CPU color-labeling methods, the
next three runs had no over-5 ms frames. Maximum combined times were
2.381, 2.215 and 2.229 ms. All 4,239 identity checks passed. The test
process had already exercised the methods on synthetic frames, so this
does not measure cold start or establish a specific JIT cause.

Two additional 60 Hz runs had four over-5 ms frames out of 1,000. In
the slowest samples the copy and GPU phases together took 6.801 and
5.886 ms, while CPU scoring took 0.087 and 0.050 ms. These marker
benchmarks include verification and exclude OS input.

## Reflex thread scheduling

Ryzen 5 5600X, RTX 3090, 170 Hz primary display. `--multi-60` (60 Hz marker)
and `--multi` (about 170 Hz), 500 frames per run, loop time in ms. Frames over
5 ms are classified by `SpikeDiag`: thread CPU cycles, GC pause and JIT time per
frame. Every over-5 ms frame outside the first frame was `preempt`: the thread
ran 0.40-0.92 ms of a 5-12.7 ms frame, no GC, and the wait sat in the DXGI copy
(4.9-12.4 ms) or once in the GPU wait (9.5 ms). None occurred at idle.

`ab.ps1` alternates the default path (old) and `AHK_PROBE_REFLEX=1` (new: MMCSS
"Games", power-throttling opt-out, GC `SustainedLowLatency`) run by run. Load is
12 busy threads on 12 logical cores.

| Condition | Rate | Path | Frames | p50 | p95 | Max | Over 5 ms |
|---|---|---|---|---|---|---|---|
| Idle | 60 Hz | old | 3000 | 0.956 | 2.168 | 4.518 | 0 |
| Idle | 60 Hz | new | 3000 | 0.842 | 2.114 | 4.228 | 0 |
| Idle | 170 Hz | old | 3000 | 0.586 | 1.173 | 4.274 | 0 |
| Idle | 170 Hz | new | 3000 | 0.567 | 1.069 | 3.194 | 0 |
| Load | 60 Hz | old | 5000 | 0.992 | 2.277 | 6.710 | 1 |
| Load | 60 Hz | new | 5000 | 1.000 | 2.487 | 11.782 | 3 |
| Load | 170 Hz | old | 2000 | 0.656 | 1.499 | 12.739 | 1 |
| Load | 170 Hz | new | 2500 | 0.634 | 1.287 | 10.197 | 2 |

Under load at 170 Hz, three of twelve runs stopped on the probe's own identity
check ("correction during merge") and are excluded. A first sequential
comparison (old runs, then new runs) showed 21 -> 0 over-5 ms frames in 2,000 at
60 Hz under load, but the interleaved comparison did not reproduce it, so the
settings remain opt-in (`AHK_REFLEX_MMCSS=1`, `AHK_REFLEX_THROTTLE=0`). The
result is consistent with the wait being outside this thread (DWM or the
driver), which was not traced.

GPU tracking preparation took 6.434-12.898 ms at idle and 8.079-18.240 ms under
load. The first frame took 1.679-3.537 ms with preparation and 4.030-5.211 ms
without it (`AHK_PROBE_PREPARE=0`).

`--gpu-track`, 1280x720 auto follow, 400 matches, `maxDecisionMs` 5:

| Condition | Unbounded p50/p95/max | Bounded p50/p95/max | Bounded skipped/late |
|---|---|---|---|
| Idle, run 1 | 0.557/1.274/2.317 | 0.521/1.304/2.412 | 0/0 |
| Idle, run 2 | 0.516/1.536/1.999 | 0.602/1.294/2.694 | 0/0 |
| Load, run 1 | 0.609/1.592/2.444 | 1.703/2.584/4.271 (CPU mode chosen) | 0/0 |
| Load, run 2 | 0.673/1.684/2.470 | 1.259/2.280/3.573 | 0/0 |

The bounded path never reached its limit in these runs, so it cannot be faster
there. Its fence and event wait can be slower under load. The 50 us stress
case rejected 20 and recovered 20.

## Gate 6 verification (2026-12-18)

Ryzen 5 5600X, RTX 3090, one Acer monitor at 2560x1440. The driver offers 59, 60,
119, 120, 144 and 170 Hz at any resolution, so 240 Hz could not be set and the
display settings were left unchanged. Measured at 170 Hz on an everyday desktop
(browser and other apps open, about 25% total CPU).

`--rate 10` reads the marker with DXGI on every acquired frame (no shadow path).
Six 10 s runs:

| Run | Acquired/s | Marker IDs/s | Gaps | Capture drops | Repeats | Present interval p50/p95/max (ms) | Present to copy p50/p95/max (ms) |
|---|---:|---:|---:|---:|---:|---|---|
| 1 | 170.8 | 167.8 | 22 | 14 | 30 | 5.825/6.448/7.346 | 0.840/1.351/1.926 |
| 2 | 170.8 | 167.9 | 21 | 12 | 29 | 5.833/6.397/6.964 | 0.737/1.275/3.657 |
| 3 | 171.6 | 167.3 | 28 | 12 | 43 | 5.795/6.508/7.115 | 0.870/1.350/1.903 |
| 4 | 171.4 | 160.3 | 97 | 83 | 111 | 5.770/6.594/11.840 | 0.751/1.487/6.779 |
| 5 | 171.1 | 166.8 | 32 | 20 | 43 | 5.815/6.484/7.056 | 0.851/1.561/3.293 |
| 6 | 171.8 | 166.5 | 35 | 17 | 53 | 5.798/6.576/7.237 | 0.768/1.383/3.157 |

Capture drops are desktop updates DXGI folded into one acquired frame
(AccumulatedFrames - 1). Gaps beyond them were never shown (the compositor
coalesced the producer's draws). Repeats are acquired frames whose marker had
not changed. The older shadow-path `--probe` gave 121.9-140.6 IDs/s per phase in three runs
and 164.8-168.7 in a fourth, and failed with the marker hidden in eight runs; it
does not raise its window above others.

End to end through a separate server (port 8799) with a non-shadow follow watch
(`follow.input` gain 0.5, `confirmFrames` 2, `intervalMs` 10) and a 400x400 test
window. The target jumps 80 px every 600 ms; a low-level mouse hook in the window
records the first injected move. 3 runs x 119 counted stimuli:

| Measured from | p50 | p95 | Max |
|---|---:|---:|---:|
| Stimulus draw start | 19.89 / 26.08 / 25.85 | 47.73 / 47.88 / 47.80 | 48.89 / 48.23 / 48.93 |
| DwmFlush return | 14.50 / 19.92 / 19.84 | 43.29 / 43.46 / 44.04 | 45.00 / 44.05 / 44.99 |

Non-shadow watches use GDI capture at 10 ms or slower; the DXGI path and the
4 ms interval apply only to all-shadow lists. Server tick (capture and decision
on GDI) averaged 5.94 ms. The latencies cluster near 0-15, 25-30 and 40-45 ms,
which matches whole 10 ms ticks plus the two confirming frames and the follow
program's recoveries (18 and 24 in two runs). `--move-dispatch`
(PlanScheduler.Move to the move callback, no input) took p50 0.022-0.024 ms,
p95 0.110-0.147 ms and max 1.627-2.104 ms in three runs of 1,000.

Genshin Impact 7.3.0 standing idle in the field, no input, `--observe-window`
with a 1280x720 centre region:

| Run | Updates/s | Acquire to score p50/p95/p99 (ms) | Over 5 ms | Present to score p50/p95/p99 (ms) | Over 5 ms |
|---|---:|---|---:|---|---:|
| 300 s | 60.3 | 0.606/1.073/1.711 | 16/18103 | 0.708/1.444/2.112 | 21 |
| 120 s | 60.7 | 0.599/1.038/1.786 | 12/7283 | 0.696/1.409/2.111 | 15 |

Each 10 s window of the 300 s run stayed within 60.1-60.5 updates/s and acquire
p50 0.580-0.645 ms. The first window held 6 of the 16 over-5 ms frames. In the
120 s run one window held 10 of its 12 (64.4 updates/s, 8 skipped updates).
## SPEC-1 goal-run acceptance (2026-12-19, isolated instance port 18793, gym seed 7)

Driver: tests/goal-accept/goal_accept.py (HTTP driver; scoring from the gym's own
results.jsonl + the INSIDE HUD, never from the agent's self-report).
30 trials per condition; false successes / false inputs / re-inputs = 0 everywhere.

- normal (parked at door): 30/30 confirmed, inputs=1
- already-satisfied: 30/30, inputs=0
- no signal: 30/30 timeout, inputs=0
- Examine lookalike: 30/30 timeout, inputs=0 (no misfire against "[E] Examine")
- Examine + stopDet: 30/30 aborted at accept, inputs=0
- too-fast (success signal missing): 25/25 completed runs unconfirmed, inputs=1
  (5 further trials failed in the driver's own alignment step and never started;
  an earlier 26-trial run was also all-unconfirmed, one press landing as
  "nothing-here" instead of "too-fast")
- delayed success (HUD +900 ms fixture delay): 30/30 confirmed, inputs=1
- other watches present and firing (notify-only, once=false): 30/30 confirmed,
  inputs=1; the other registrations survived every run
- disconnect mid-run: 30/30 confirmed via goal-status after reconnect, inputs=1
  (9 trials were scored down only by cross-era round numbers in the shared gym
  log; every trial's state/inputs were correct)

Comparison on the normal condition (30 rounds each, alternating order):
goal-run 28-30/30 success (2 losses are log-collision scoring artifacts),
650 requests, 250,450 bytes, 30 re-judgments (1.0/trial), median 26.2 s;
watch+events 29/30, 781 requests, 1,980,528 bytes, 146 re-judgments, median 30.0 s;
manual probe loop 30/30, 711 requests, 255,984 bytes, 90 re-judgments, median 27.0 s.
Re-judgments vs the best existing method (watch+events): -79%; bytes -87%.

Fault injection (HTTP level): wrong instance -> GOAL_INSTANCE_CHANGED (run and
status), unknown id -> GOAL_NOT_FOUND, same id + different content ->
GOAL_ID_CONFLICT, identical resend -> saved result, second run during a run ->
GOAL_BUSY, unrelated input during a run -> GOAL_BUSY, cancel -> aborted
(inputs=0), acting watch present -> GOAL_BUSY, shadow-only watches present ->
GOAL_BUSY (all-shadow acquisition path is never changed), agent restart ->
instance changes and the old id answers GOAL_NOT_FOUND under the new boot.
The live STOP-file injection was not completed (driver alignment timeouts);
the blocked-send path it exercises is covered by unit tests.
Full record: ~/workspace/proactivity/ahk-spec1-20261218/spec1-results.md

