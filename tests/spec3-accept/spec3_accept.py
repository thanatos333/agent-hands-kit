"""SPEC-3 acceptance driver (runs on the PC, isolated instance only).

Talks to the isolated desktop-agent on port 18794 (DESKTOP_AGENT_DIR
D:\\strata-work\\spec3-agent) and drives the spec3-mock fixture window through
its command file. Detection latency is measured from the mock's own logged
publish timestamp (same PC clock) to the wait-for response receipt.

Modes:
  latency --group A|C|DROP --kind win|uia --trials N --stages 10
      A = legacy 150 ms polling (no waitPolicy), C = waitPolicy=signal,
      DROP = signal requested but the server was started with
      AHK_WAIT_DROP_SIGNALS=1 (all notifications dropped; safety net only).
      Each trial chains `stages` waits: stage i+1 is issued only after
      stage i completed, so detection lag accumulates into the trial total.
  stable  -- flicker probes with stableMs 40 and 100 (no early success).
  seqtest -- functional sequence checks (waits in the report, BAD_ARGUMENT
      rejections before any side effect).
Results are appended as JSON lines to --out.
"""
import argparse, ctypes, json, math, random, sys, time
import urllib.request, urllib.error

PORT = 18794
BASE = f"http://127.0.0.1:{PORT}/cmd"
TOKEN = open(r"D:\strata-work\spec3-agent\token.txt").read().strip()
CMD = r"D:\strata-work\spec3-fixtures\cmd.txt"
LOG = r"D:\strata-work\spec3-fixtures\mock-log.jsonl"
RUN = str(int(time.time()))  # token prefix: never collides with earlier runs' log records


def now_ms():
    return time.time() * 1000.0


def post(req, timeout=30):
    body = json.dumps(req).encode()
    r = urllib.request.Request(BASE, data=body, headers={"X-Token": TOKEN, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(r, timeout=timeout) as resp:
            return json.loads(resp.read().decode()), now_ms()
    except urllib.error.HTTPError as e:
        return json.loads(e.read().decode()), now_ms()


def cmd(line):
    # The mock polls the file every few ms; a write can lose the sharing
    # race on Windows. Retry briefly instead of failing the trial.
    for attempt in range(60):
        try:
            with open(CMD, "a", encoding="utf-8") as f:
                f.write(line + "\n")
            return
        except PermissionError:
            time.sleep(0.02)
    raise PermissionError("cmd file stayed locked")


def published(token, kind=None, after_count=0, timeout_s=5):
    """Return the publish records for token from the mock log."""
    end = time.time() + timeout_s
    while time.time() < end:
        try:
            recs = []
            with open(LOG, encoding="utf-8") as f:
                for ln in f:
                    try:
                        rec = json.loads(ln)
                    except Exception:
                        continue
                    if rec.get("token") == token and (kind is None or rec.get("kind") == kind):
                        recs.append(rec)
            if len(recs) > after_count:
                return recs
        except FileNotFoundError:
            pass
        time.sleep(0.01)
    return []


def foreground_mock():
    hwnd = ctypes.windll.user32.FindWindowW(None, "Spec3Mock Main")
    if hwnd:
        ctypes.windll.user32.SetForegroundWindow(hwnd)
        time.sleep(0.05)
    return hwnd


def pctl(values, p):
    if not values:
        return None
    vs = sorted(values)
    return vs[max(0, math.ceil(p * len(vs)) - 1)]


def median(values):
    return pctl(values, 0.5)


def latency_run(group, kind, trials, stages, out):
    policy = None if group == "A" else {"mode": "signal", "stableMs": 0}
    lat, totals, fails = [], [], 0
    sources = {}
    for t in range(trials):
        cmd("reset")
        time.sleep(0.05)
        if kind == "uia":
            foreground_mock()
        trial_start = now_ms()
        for sgi in range(stages):
            delay = random.Random(f"{t}-{sgi}").randint(20, 300)
            token = f"{RUN}-{group}-{kind}-{t}-{sgi}"
            cmd(f"{kind} {delay} {token}")
            cond = {"windowExists": f"Spec3Confirm {token}"} if kind == "win" else {"uiaText": f"Saved {token}"}
            req = {"action": "wait-for", "cond": cond, "timeoutMs": 5000}
            if policy:
                req["waitPolicy"] = policy
            resp, end = post(req)
            recs = published(token, kind="win" if kind == "win" else "uia")
            if not resp.get("ok") or not recs:
                fails += 1
                with open(out, "a", encoding="utf-8") as f:
                    f.write(json.dumps({"group": group, "kind": kind, "trial": t, "stage": sgi, "fail": True, "resp": resp}) + "\n")
                continue
            lag = end - recs[0]["publishedUnixMs"]
            lat.append(lag)
            st = (resp.get("data") or {}).get("waitStats") or {}
            if st:
                sources[st.get("source")] = sources.get(st.get("source"), 0) + 1
            with open(out, "a", encoding="utf-8") as f:
                f.write(json.dumps({"group": group, "kind": kind, "trial": t, "stage": sgi,
                                    "delayMs": delay, "latencyMs": round(lag, 1), "waitStats": st}) + "\n")
        totals.append(now_ms() - trial_start)
    summary = {"mode": "latency", "group": group, "kind": kind, "trials": trials, "stages": stages,
               "samples": len(lat), "fails": fails,
               "latencyMedianMs": None if not lat else round(median(lat), 1),
               "latencyP95Ms": None if not lat else round(pctl(lat, 0.95), 1),
               "totalMedianMs": None if not totals else round(median(totals), 1),
               "sources": sources}
    with open(out, "a", encoding="utf-8") as f:
        f.write(json.dumps({"summary": summary}) + "\n")
    print(json.dumps(summary))


def stable_run(out):
    results = []
    for stable_ms in (40, 100):
        token = f"{RUN}-flick-{stable_ms}"
        cmd("reset"); time.sleep(0.05)
        cmd(f"flicker 150 {token}")
        req = {"action": "wait-for", "cond": {"windowExists": f"Spec3Confirm {token}"},
               "timeoutMs": 5000, "waitPolicy": {"mode": "signal", "stableMs": stable_ms}}
        resp, end = post(req)
        recs = published(token, kind="win")
        ok = bool(resp.get("ok")) and len(recs) >= 2
        # success must not precede second publish + stableMs (15 ms tolerance
        # for clock/HTTP granularity); the first appearance lasted only 30 ms.
        earliest = recs[-1]["publishedUnixMs"] + stable_ms - 15 if ok else None
        not_early = ok and end >= earliest
        results.append({"stableMs": stable_ms, "met": ok, "notEarly": not_early,
                        "endMinusSecondPublish": None if not ok else round(end - recs[-1]["publishedUnixMs"], 1),
                        "waitStats": (resp.get("data") or {}).get("waitStats")})
        cmd("reset"); time.sleep(0.05)
    summary = {"mode": "stable", "results": results,
               "pass": all(r["met"] and r["notEarly"] for r in results)}
    with open(out, "a", encoding="utf-8") as f:
        f.write(json.dumps({"summary": summary}) + "\n")
    print(json.dumps(summary))


def seqtest_run(out):
    checks = []
    def expect_bad(name, req):
        resp, _ = post(req)
        checks.append({"name": name, "badArgument": (not resp.get("ok")) and resp.get("code") == "BAD_ARGUMENT", "resp": resp})
    foreground_mock()
    token = f"{RUN}-seq-ok-0"
    cmd("reset"); time.sleep(0.05)
    cmd(f"win 200 {token}")
    seq = {"action": "sequence", "receipt": False, "steps": [
        {"do": "key", "chord": "shift", "expect": {"windowExists": f"Spec3Confirm {token}"},
         "expectTimeoutMs": 3000, "waitPolicy": {"mode": "signal", "stableMs": 0}}]}
    resp, _ = post(seq)
    steps = (resp.get("data") or {}).get("steps") or []
    waits = steps[0].get("waits") if steps else None
    checks.append({"name": "sequence expect signal ok + waits in report",
                   "pass": bool(resp.get("ok")) and bool(waits) and "expect" in (waits or {}), "waits": waits})
    expect_bad("parent sequence waitPolicy rejected",
               {"action": "sequence", "waitPolicy": {"mode": "signal"}, "steps": [{"do": "key", "chord": "shift"}]})
    expect_bad("choose + waitPolicy rejected",
               {"action": "sequence", "steps": [{"do": "choose", "waitPolicy": {"mode": "signal"}, "cases": []}]})
    expect_bad("waitPolicy without condition rejected",
               {"action": "sequence", "steps": [{"do": "key", "chord": "shift", "waitPolicy": {"mode": "signal"}}]})
    expect_bad("stableMs over timeout rejected",
               {"action": "wait-for", "cond": {"windowExists": "Nope"}, "timeoutMs": 500,
                "waitPolicy": {"mode": "signal", "stableMs": 600}})
    expect_bad("unknown waitPolicy key rejected",
               {"action": "wait-for", "cond": {"windowExists": "Nope"}, "timeoutMs": 500,
                "waitPolicy": {"mode": "signal", "fast": 1}})
    expect_bad("any + waitPolicy rejected",
               {"action": "wait-for", "any": [{"windowExists": "Nope"}],
                "waitPolicy": {"mode": "signal"}})
    expect_bad("timeout below 100 with policy rejected",
               {"action": "wait-for", "cond": {"windowExists": "Nope"}, "timeoutMs": 50,
                "waitPolicy": {"mode": "signal"}})
    status, _ = post({"action": "status"})
    feats = (status.get("data") or {}).get("features") or []
    checks.append({"name": "status advertises wait.signal.v1", "pass": "wait.signal.v1" in feats, "features": feats})
    summary = {"mode": "seqtest", "checks": checks,
               "pass": all(c.get("pass", c.get("badArgument")) for c in checks)}
    with open(out, "a", encoding="utf-8") as f:
        f.write(json.dumps({"summary": summary}) + "\n")
    print(json.dumps(summary))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=["latency", "stable", "seqtest"])
    ap.add_argument("--group", default="C")
    ap.add_argument("--kind", default="win")
    ap.add_argument("--trials", type=int, default=20)
    ap.add_argument("--stages", type=int, default=10)
    ap.add_argument("--out", default=r"D:\strata-work\spec3-fixtures\accept-results.jsonl")
    a = ap.parse_args()
    if a.mode == "latency":
        latency_run(a.group, a.kind, a.trials, a.stages, a.out)
    elif a.mode == "stable":
        stable_run(a.out)
    else:
        seqtest_run(a.out)


if __name__ == "__main__":
    main()
