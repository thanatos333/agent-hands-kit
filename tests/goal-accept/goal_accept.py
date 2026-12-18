#!/usr/bin/env python3
"""SPEC-1 goal-run acceptance driver (isolated instance on port 18793 only).

Talks HTTP to the isolated desktop-agent, drives reflex-gym, and scores every
trial from the gym's own log (independent ground truth), never from the
agent's self-report alone. Results are appended to accept-results.jsonl.
"""
import base64, io, json, math, os, re, socket, subprocess, sys, threading, time
import urllib.request, urllib.error
from PIL import Image, ImageDraw

PORT = 18793
BASE = f"http://127.0.0.1:{PORT}/cmd"
TOKEN = open("/tmp/krtest/goal-token").read().strip()
OWNER = "goal-accept"
WORK = os.path.dirname(os.path.abspath(__file__))
RESULTS = os.path.join(WORK, "accept-results.jsonl")
GYM_LOG_LOCAL = os.path.join(WORK, "gym-log.jsonl")
GYM_LOG_DELAY_LOCAL = os.path.join(WORK, "gym-log-delay.jsonl")
SSH = ["ssh", "-F", "/tmp/krtest/config", "pc"]
SCP = ["scp", "-F", "/tmp/krtest/config-tunnel"]

stats = {"requests": 0, "bytes": 0}
_lock = threading.Lock()

def post(obj, timeout=60):
    body = json.dumps(obj).encode()
    req = urllib.request.Request(BASE, data=body, headers={"X-Token": TOKEN, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            raw = r.read()
    except urllib.error.HTTPError as e:
        raw = e.read()
    except Exception as e:
        return {"ok": False, "error": f"TRANSPORT {e}", "_transport": True}
    with _lock:
        stats["requests"] += 1
        stats["bytes"] += len(body) + len(raw)
    try:
        return json.loads(raw)
    except Exception:
        return {"ok": False, "error": "UNPARSEABLE", "raw": raw[:200].decode("utf-8", "replace")}

def snap_stats():
    with _lock:
        return dict(stats)

def err_code(resp):
    if resp.get("code"):
        return str(resp["code"])
    e = str(resp.get("error", ""))
    m = re.search(r"(GOAL_[A-Z_]+|BAD_ARGUMENT|AGENT_STOPPED|LIVE_[A-Z_]+|DETECTOR_[A-Z_]+|ANCHOR_[A-Z_]+|WINDOW_[A-Z_]+|DESKTOP_[A-Z_]+|MEANING_REQUIRED|RECT_[A-Z_]+)", e)
    return m.group(1) if m else ("OK" if resp.get("ok") else "ERR:" + e[:80])

def record(rec):
    rec["at"] = time.strftime("%H:%M:%S")
    with open(RESULTS, "a") as f:
        f.write(json.dumps(rec) + "\n")
    print(json.dumps(rec), flush=True)

# ---------------------------------------------------------------- gym state
STATE = {"hwnd": None, "client": (208, 181), "instance": None, "round": 0, "door": None, "sign": None}

def refresh_window():
    w = post({"action": "windows"})
    for win in w.get("data", {}).get("windows", []):
        if win.get("process") == "reflex-gym":
            STATE["hwnd"] = win["hwnd"]
            c = win.get("client") or [win["x"] + 8, win["y"] + 31, 800, 600]
            STATE["client"] = (c[0], c[1])
            return win
    raise RuntimeError("gym window not found")

def fetch_log(delay=False):
    src = "D:/strata-work/goal-gym/results-delay.jsonl" if delay else "D:/strata-work/goal-gym/results.jsonl"
    dst = GYM_LOG_DELAY_LOCAL if delay else GYM_LOG_LOCAL
    subprocess.run(SCP + [f"pc:{src}", dst], capture_output=True, timeout=25)
    out = []
    if os.path.exists(dst):
        for line in open(dst):
            line = line.strip()
            if line:
                try: out.append(json.loads(line))
                except Exception: pass
    return out

def new_round(delay=False):
    prev = STATE["round"]
    post({"action": "key", "chord": "F5", "hwnd": STATE["hwnd"], "owner": OWNER})
    time.sleep(0.45)
    log = fetch_log(delay)
    rounds = [e for e in log if e.get("ev") == "round"]
    if rounds and rounds[-1]["round"] == prev and prev != 0:
        time.sleep(1.5)
        log = fetch_log(delay)
    log = fetch_log(delay)
    rounds = [e for e in log if e.get("ev") == "round"]
    if not rounds:
        raise RuntimeError("no round event in gym log")
    r = rounds[-1]
    STATE["round"] = r["round"]; STATE["door"] = r["door"]; STATE["sign"] = r["sign"]
    return r

def uses(round_no, delay=False):
    return [e for e in fetch_log(delay) if e.get("ev") == "use" and e.get("round") == round_no]

# ---------------------------------------------------------------- figure tracking
_tpl = None
def figure_template_b64():
    global _tpl
    if _tpl: return _tpl
    img = Image.new("RGB", (18, 18), (58, 58, 64))
    ImageDraw.Draw(img).ellipse([0, 0, 17, 17], fill=(230, 230, 235))
    buf = io.BytesIO(); img.save(buf, "PNG")
    _tpl = base64.b64encode(buf.getvalue()).decode()
    return _tpl

_hist = []
def figure_pos():
    """Client coords of the figure centre, or None. Searches near the last hit."""
    cx, cy = STATE["client"]
    if _hist:
        lx, ly = _hist[-1][1], _hist[-1][2]
        rect = [cx + lx - 170, cy + ly - 170, 340, 340]
    else:
        rect = [cx + 150, cy + 260, 500, 340]
    r = post({"action": "find-image", "templateBase64": figure_template_b64(), "rect": rect}, timeout=30)
    d = r.get("data") or {}
    if not d.get("found"):
        _hist.clear()
        r = post({"action": "find-image", "templateBase64": figure_template_b64(), "rect": [cx, cy, 816, 639]}, timeout=60)
        d = r.get("data") or {}
        if not d.get("found"):
            return None
    x, y = d["centerX"] - cx, d["centerY"] - cy
    _hist.append((time.time(), x, y))
    if len(_hist) > 6: _hist.pop(0)
    return (x, y)

def speed():
    if len(_hist) < 2: return 999.0
    (t1, x1, y1), (t2, x2, y2) = _hist[-2], _hist[-1]
    dt = t2 - t1
    return math.hypot(x2 - x1, y2 - y1) / dt if dt > 0.05 else 999.0

def hold(key, ms):
    return post({"action": "hold", "key": key, "ms": ms, "hwnd": STATE["hwnd"], "owner": OWNER})

def move_to(tx, ty, tol=12):
    for _ in range(48):
        p = figure_pos()
        if p is None: return False
        dx, dy = tx - p[0], ty - p[1]
        dist = math.hypot(dx, dy)
        if dist <= tol: return True
        if abs(dx) >= abs(dy):
            key, d = ("D" if dx > 0 else "A"), abs(dx)
        else:
            key, d = ("S" if dy > 0 else "W"), abs(dy)
        ms = max(50, min(350, int(d / 170 * 1000 * 0.55)))
        hold(key, ms)
        time.sleep(0.03)
    return False

def settle():
    for _ in range(16):
        figure_pos()
        if speed() < 6:
            figure_pos()
            if speed() < 6: return True
        time.sleep(0.18)
    return False

def go_stopped(tx, ty, ok_dist):
    for _ in range(7):
        move_to(tx, ty, tol=10)
        if settle():
            p = figure_pos()
            if p and math.hypot(tx - p[0], ty - p[1]) <= ok_dist:
                return True
    return False

# ---------------------------------------------------------------- goal helpers
PREFIX = os.environ.get("RID_PREFIX", "")
def goal_run(rid, timeout=30, **kw):
    req = {"action": "goal-run", "instanceId": STATE["instance"], "owner": OWNER, "runId": PREFIX + rid,
           "hwnd": STATE["hwnd"], "recipe": "gym-enter-v1", "trigger": "door", "success": "inside", "maxInputs": 1, "maxInputs": 1}
    req.update(kw)
    return post(req, timeout=timeout)

def goal_status(rid):
    return post({"action": "goal-status", "instanceId": STATE["instance"], "owner": OWNER, "runId": PREFIX + rid})

def goal_cancel(rid):
    return post({"action": "goal-cancel", "instanceId": STATE["instance"], "owner": OWNER, "runId": PREFIX + rid})

def hygiene():
    ws = post({"action": "watch-status"})
    d = ws.get("data") or {}
    held = d.get("held") or []
    goal = d.get("goal") or {}
    return {"held": held, "goalActive": bool(goal.get("active")), "watches": [w.get("id") for w in (d.get("watches") or [])]}

def run_trial(cond, idx, expect_state, expect_inputs, setup_fn, run_kw=None, delay=False, settle_after=0.4):
    rid = f"{cond}-{idx:02d}"
    before = snap_stats()
    t0 = time.time()
    try:
        setup_fn()
        resp = goal_run(rid, timeout=40, **(run_kw or {}))
    except Exception as e:
        record({"cond": cond, "trial": idx, "pass": False, "why": f"driver exception {e}"})
        return False
    time.sleep(settle_after)
    u = uses(STATE["round"], delay)
    entered = [x for x in u if x.get("result") == "entered"]
    hyg = hygiene()
    after = snap_stats()
    if resp.get("ok"):
        got_state = (resp.get("data") or {}).get("state")
        got_inputs = (resp.get("data") or {}).get("inputs")
    else:
        got_state = {"GOAL_TIMEOUT": "timeout", "GOAL_ABORTED": "aborted", "GOAL_UNCONFIRMED": "unconfirmed"}.get(err_code(resp), err_code(resp))
        got_inputs = None
        det = resp.get("detail") or {}
        if isinstance(det, dict): got_inputs = det.get("inputs")
    ok = (got_state == expect_state and got_inputs == expect_inputs
          and len(entered) == (1 if expect_state in ("confirmed", "already-satisfied") and cond != "already" else len(entered))
          and hyg["held"] == [] and not hyg["goalActive"])
    if cond == "already":
        ok = got_state == "already-satisfied" and got_inputs == 0 and len(u) == 1 and hyg["held"] == [] and not hyg["goalActive"]
    elif expect_state == "confirmed":
        ok = ok and len(u) == 1 and entered and u[0].get("result") == "entered"
    elif expect_state in ("timeout", "aborted"):
        ok = ok and len(u) == 0
    elif cond == "toofast":
        ok = got_state == "unconfirmed" and got_inputs == 1 and len(u) == 1 and u[0].get("result") == "too-fast" and hyg["held"] == [] and not hyg["goalActive"]
    record({"cond": cond, "trial": idx, "pass": bool(ok), "state": got_state, "inputs": got_inputs,
            "gymUses": [(x.get("result")) for x in u], "hygiene": hyg, "elapsedMs": int((time.time() - t0) * 1000),
            "requests": after["requests"] - before["requests"], "bytes": after["bytes"] - before["bytes"],
            "err": None if resp.get("ok") else err_code(resp)})
    return bool(ok)

# ---------------------------------------------------------------- setup phase
def phase_setup():
    st = post({"action": "status"})
    STATE["instance"] = st["data"]["instanceId"]
    print("instance", STATE["instance"], "features", st["data"].get("features"), flush=True)
    refresh_window()
    post({"action": "focus", "window": "Reflex Gym", "owner": OWNER})
    new_round()
    door, sign = STATE["door"], STATE["sign"]
    print("round", STATE["round"], "door", door, "sign", sign, flush=True)
    # figure goes to the door so the Enter prompt is on screen for the template capture
    assert go_stopped(door[0], door[1], 24), "could not park at door"
    r = post({"action": "detector-add", "id": "door", "kind": "template", "rect": [330, 440, 170, 30],
              "anchor": "reflex-gym", "meaning": "the [E] Enter prompt is shown by the door",
              "notMeaning": "that pressing E now will succeed", "templateRect": [360, 447, 84, 22]})
    print("add door:", err_code(r), flush=True)
    r = post({"action": "detector-add", "id": "inside", "kind": "color", "rect": [668, 560, 120, 32],
              "anchor": "reflex-gym", "color": "#28C85A", "tol": 30,
              "meaning": "the HUD shows INSIDE (the figure is inside the door)",
              "notMeaning": "that the entry happened just now"})
    print("add inside:", err_code(r), flush=True)
    # inside samples: neg while OUTSIDE
    for i in range(3):
        print("inside neg", i, err_code(post({"action": "detector-sample", "id": "inside", "label": "neg"})), flush=True)
    # door pos samples (prompt visible, figure parked)
    for i in range(2):
        print("door pos", i, err_code(post({"action": "detector-sample", "id": "door", "label": "pos"})), flush=True)
    # driver enters so INSIDE can be sampled
    post({"action": "hold", "key": "E", "ms": 80, "hwnd": STATE["hwnd"], "owner": OWNER})
    time.sleep(0.4)
    for i in range(3):
        print("inside pos", i, err_code(post({"action": "detector-sample", "id": "inside", "label": "pos"})), flush=True)
    print("inside calibrate:", json.dumps(post({"action": "detector-calibrate", "id": "inside"}).get("data"))[:200], flush=True)
    # new round; door neg samples with no prompt (figure at spawn)
    new_round()
    for i in range(2):
        print("door neg", i, err_code(post({"action": "detector-sample", "id": "door", "label": "neg"})), flush=True)
    # go to the sign: Examine prompt (hard negative for door, template for examine)
    sign = STATE["sign"]
    assert go_stopped(sign[0], sign[1], 24), "could not park at sign"
    r = post({"action": "detector-add", "id": "examine", "kind": "template", "rect": [330, 440, 170, 30],
              "anchor": "reflex-gym", "meaning": "the [E] Examine prompt is shown by the sign",
              "notMeaning": "that the door can be entered here", "templateRect": [360, 447, 96, 22]})
    print("add examine:", err_code(r), flush=True)
    for i in range(3):
        print("examine pos", i, err_code(post({"action": "detector-sample", "id": "examine", "label": "pos"})), flush=True)
        print("door neg(examine)", i, err_code(post({"action": "detector-sample", "id": "door", "label": "neg"})), flush=True)
    # examine negatives: Enter prompt + no prompt
    door = STATE["door"]
    assert go_stopped(door[0], door[1], 24), "could not park at door (2)"
    for i in range(2):
        print("examine neg(enter)", i, err_code(post({"action": "detector-sample", "id": "examine", "label": "neg"})), flush=True)
        print("door pos", i + 2, err_code(post({"action": "detector-sample", "id": "door", "label": "pos"})), flush=True)
    new_round()
    print("examine neg(none)", err_code(post({"action": "detector-sample", "id": "examine", "label": "neg"})), flush=True)
    print("door calibrate:", json.dumps(post({"action": "detector-calibrate", "id": "door"}).get("data"))[:240], flush=True)
    print("examine calibrate:", json.dumps(post({"action": "detector-calibrate", "id": "examine"}).get("data"))[:240], flush=True)
    # shadow trial for door: 3 real prompt appearances, then review-arm
    post({"action": "watch", "watches": [{"det": "door", "shadow": True}]})
    for k in range(3):
        new_round()
        d = STATE["door"]
        assert go_stopped(d[0], d[1], 24), f"shadow trial park {k}"
        time.sleep(0.3)
    time.sleep(0.5)
    rv = post({"action": "detector-review", "id": "door", "all": "real", "minReal": 2})
    print("door review:", json.dumps(rv.get("data") or rv.get("error"))[:240], flush=True)
    post({"action": "watch", "watches": [], "owner": OWNER})
    lst = post({"action": "detector-list"})
    print("detectors:", json.dumps(lst.get("data"))[:500], flush=True)
    print("SETUP_DONE", flush=True)



# ---------------------------------------------------------------- trial phases
def init_state():
    st = post({"action": "status"})
    STATE["instance"] = st["data"]["instanceId"]
    refresh_window()
    post({"action": "focus", "window": "Reflex Gym", "owner": OWNER})
    print("phase init: instance", STATE["instance"], "hwnd", STATE["hwnd"], flush=True)

def setup_at_door(delay=False):
    new_round(delay)
    assert go_stopped(STATE["door"][0], STATE["door"][1], 24), "park at door failed"

def setup_at_sign():
    new_round()
    assert go_stopped(STATE["sign"][0], STATE["sign"][1], 24), "park at sign failed"

def phase_C1():
    init_state(); n = 0
    for i in range(1, 31):
        n += run_trial("normal", i, "confirmed", 1, setup_at_door, {"deadlineMs": 8000, "withinMs": 2000, "settleMs": 250})
    print(f"C1_DONE {n}/30", flush=True)

def phase_C2():
    init_state(); n = 0
    def setup():
        setup_at_door()
        post({"action": "hold", "key": "E", "ms": 80, "hwnd": STATE["hwnd"], "owner": OWNER})
        time.sleep(0.4)
    for i in range(1, 31):
        n += run_trial("already", i, "already-satisfied", 0, setup, {"deadlineMs": 8000, "withinMs": 2000})
    print(f"C2_DONE {n}/30", flush=True)

def phase_C3():
    init_state(); n = 0
    for i in range(1, 31):
        n += run_trial("nosignal", i, "timeout", 0, lambda: new_round(), {"deadlineMs": 3000, "withinMs": 1500})
    print(f"C3_DONE {n}/30", flush=True)

def phase_C4():
    init_state(); n = 0
    for i in range(1, 31):
        n += run_trial("examine", i, "timeout", 0, setup_at_sign, {"deadlineMs": 4000, "withinMs": 1500})
    print(f"C4_DONE {n}/30", flush=True)

def phase_C4b():
    init_state(); n = 0
    for i in range(1, 31):
        n += run_trial("examinestop", i, "aborted", 0, setup_at_sign, {"deadlineMs": 4000, "withinMs": 1500, "stopDet": "examine"})
    print(f"C4B_DONE {n}/30", flush=True)

def phase_C5():
    init_state(); n = 0
    for i in range(1, 31):
        rid = f"toofast-{i:02d}"
        before = snap_stats(); t0 = time.time()
        try:
            new_round()
            d = STATE["door"]
            assert go_stopped(d[0], d[1] + 200, 8), "align below door failed"
            post({"action": "keydown", "key": "W", "hwnd": STATE["hwnd"], "owner": OWNER})
            resp = goal_run(rid, timeout=40, deadlineMs=7000, withinMs=2000, settleMs=250)
            post({"action": "keyup", "key": "W", "hwnd": STATE["hwnd"], "owner": OWNER})
        except Exception as e:
            record({"cond": "toofast", "trial": i, "pass": False, "why": f"driver exception {e}"}); continue
        time.sleep(0.4)
        u = uses(STATE["round"]); hyg = hygiene(); after = snap_stats()
        state = (resp.get("data") or {}).get("state") if resp.get("ok") else {"GOAL_UNCONFIRMED": "unconfirmed", "GOAL_TIMEOUT": "timeout", "GOAL_ABORTED": "aborted"}.get(err_code(resp), err_code(resp))
        inputs = (resp.get("data") or {}).get("inputs") if resp.get("ok") else (resp.get("detail") or {}).get("inputs")
        ok = state == "unconfirmed" and inputs == 1 and len(u) == 1 and u[0].get("result") == "too-fast" and hyg["held"] == [] and not hyg["goalActive"]
        record({"cond": "toofast", "trial": i, "pass": bool(ok), "state": state, "inputs": inputs,
                "gymUses": [x.get("result") for x in u], "hygiene": hyg, "elapsedMs": int((time.time() - t0) * 1000),
                "requests": after["requests"] - before["requests"], "bytes": after["bytes"] - before["bytes"], "err": None if resp.get("ok") else err_code(resp)})
        n += bool(ok)
    print(f"C5_DONE {n}/30", flush=True)

def gym_restart(delay):
    subprocess.run(SSH + ["taskkill /IM reflex-gym.exe /F"], capture_output=True, timeout=60)
    time.sleep(1.0)
    task = "AronaGoalGymDelay" if delay else "AronaGoalGym"
    subprocess.run(SSH + [f"schtasks /run /tn {task}"], capture_output=True, timeout=60)
    time.sleep(3.0)
    refresh_window()
    post({"action": "focus", "window": "Reflex Gym", "owner": OWNER})

def phase_C6():
    init_state()
    gym_restart(delay=True)
    n = 0
    for i in range(1, 31):
        n += run_trial("delayed", i, "confirmed", 1, lambda: setup_at_door(delay=True),
                       {"deadlineMs": 9000, "withinMs": 3000, "settleMs": 250}, delay=True)
    gym_restart(delay=False)
    print(f"C6_DONE {n}/30", flush=True)

def phase_C7():
    init_state()
    post({"action": "watch", "watches": [{"det": "door", "once": False, "releaseHeld": False}, {"det": "inside", "once": False, "releaseHeld": False}], "owner": OWNER})
    n = 0
    for i in range(1, 31):
        n += run_trial("otherwatch", i, "confirmed", 1, setup_at_door, {"deadlineMs": 8000, "withinMs": 2000, "settleMs": 250})
    post({"action": "watch", "watches": [], "owner": OWNER})
    print(f"C7_DONE {n}/30", flush=True)

def phase_C8():
    init_state(); n = 0
    for i in range(1, 31):
        rid = f"disconnect-{i:02d}"
        before = snap_stats(); t0 = time.time()
        try:
            setup_at_door()
            body = json.dumps({"action": "goal-run", "instanceId": STATE["instance"], "owner": OWNER, "runId": rid,
                               "hwnd": STATE["hwnd"], "recipe": "gym-enter-v1", "trigger": "door", "success": "inside", "maxInputs": 1,
                               "deadlineMs": 8000, "withinMs": 2000, "settleMs": 250}).encode()
            s = socket.create_connection(("127.0.0.1", PORT), timeout=10)
            s.sendall(b"POST /cmd HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Token: " + TOKEN.encode() +
                      b"\r\nContent-Type: application/json\r\nContent-Length: " + str(len(body)).encode() + b"\r\n\r\n" + body)
            s.settimeout(0.7)
            try: s.recv(4096)
            except socket.timeout: pass
            s.close()
            state = None; inputs = None
            for _ in range(30):
                time.sleep(0.6)
                st = goal_status(rid)
                d = st.get("data") or {}
                if d.get("state") in ("confirmed", "already-satisfied", "timeout", "aborted", "unconfirmed"):
                    state = d.get("state"); inputs = d.get("inputs"); break
        except Exception as e:
            record({"cond": "disconnect", "trial": i, "pass": False, "why": f"driver exception {e}"}); continue
        time.sleep(0.3)
        u = uses(STATE["round"]); hyg = hygiene(); after = snap_stats()
        ok = state == "confirmed" and inputs == 1 and len(u) == 1 and u[0].get("result") == "entered" and hyg["held"] == [] and not hyg["goalActive"]
        record({"cond": "disconnect", "trial": i, "pass": bool(ok), "state": state, "inputs": inputs,
                "gymUses": [x.get("result") for x in u], "hygiene": hyg, "elapsedMs": int((time.time() - t0) * 1000),
                "requests": after["requests"] - before["requests"], "bytes": after["bytes"] - before["bytes"]})
        n += bool(ok)
    print(f"C8_DONE {n}/30", flush=True)

# ---------------------------------------------------------------- comparison phase
def probe_over(det):
    r = post({"action": "detector-probe", "ids": [det]})
    s = ((r.get("data") or {}).get("scores") or {}).get(det) or {}
    return bool(s.get("over")), s.get("score")

def events_cursor():
    r = post({"action": "events", "waitMs": 0})
    return (r.get("data") or {}).get("next", 0)

def wait_fire(cur, det, timeout_s):
    """Poll events until a watch-fire for det appears. Returns (new_cursor, rejudgments, seen)."""
    rej = 0; t0 = time.time()
    while time.time() - t0 < timeout_s:
        r = post({"action": "events", "since": cur, "waitMs": 1500, "kinds": ["fire"]}, timeout=20)
        rej += 1
        d = r.get("data") or {}
        cur = d.get("next", cur)
        for ev in d.get("events") or []:
            if ev.get("type") == "fire" and ev.get("det") == det:
                return cur, rej, True
    return cur, rej, False

def phase_CMP():
    init_state()
    agg = {}
    def acc(method, ok, reqs, byts, rej, ms):
        a = agg.setdefault(method, {"trials": 0, "success": 0, "requests": 0, "bytes": 0, "rejudgments": 0, "ms": []})
        a["trials"] += 1; a["success"] += bool(ok); a["requests"] += reqs; a["bytes"] += byts; a["rejudgments"] += rej; a["ms"].append(ms)
    for i in range(1, 31):
        for method in ("goal", "watch", "manual"):
            before = snap_stats(); t0 = time.time(); ok = False; rej = 0
            try:
                if method == "goal":
                    setup_at_door()
                    resp = goal_run(f"cmp-goal-{i:02d}", timeout=40, deadlineMs=8000, withinMs=2000, settleMs=250)
                    ok = bool(resp.get("ok")) and (resp.get("data") or {}).get("state") == "confirmed"
                    rej = 1
                elif method == "watch":
                    cur = events_cursor()
                    post({"action": "watch", "watches": [{"det": "door", "shadow": True}, {"det": "inside", "shadow": True}], "owner": OWNER})
                    rej += 1
                    setup_at_door()
                    cur, r1, seen = wait_fire(cur, "door", 6); rej += r1
                    if seen:
                        post({"action": "hold", "key": "E", "ms": 80, "hwnd": STATE["hwnd"], "owner": OWNER}); rej += 1
                        cur, r2, seen2 = wait_fire(cur, "inside", 6); rej += r2
                        ok = seen2
                    post({"action": "watch", "watches": [], "owner": OWNER}); rej += 1
                else:
                    setup_at_door()
                    seen = False
                    for _ in range(24):
                        over, _sc = probe_over("door"); rej += 1
                        if over: seen = True; break
                        time.sleep(0.2)
                    if seen:
                        post({"action": "hold", "key": "E", "ms": 80, "hwnd": STATE["hwnd"], "owner": OWNER}); rej += 1
                        for _ in range(24):
                            over, _sc = probe_over("inside"); rej += 1
                            if over: ok = True; break
                            time.sleep(0.2)
            except Exception as e:
                print("cmp exception", method, i, e, flush=True)
            after = snap_stats()
            u = uses(STATE["round"])
            entered = any(x.get("result") == "entered" for x in u)
            record({"cond": "cmp-" + method, "trial": i, "pass": bool(ok and entered), "gymUses": [x.get("result") for x in u],
                    "requests": after["requests"] - before["requests"], "bytes": after["bytes"] - before["bytes"],
                    "rejudgments": rej, "elapsedMs": int((time.time() - t0) * 1000)})
            acc(method, ok and entered, after["requests"] - before["requests"], after["bytes"] - before["bytes"], rej, int((time.time() - t0) * 1000))
    for m, a in agg.items():
        ms = sorted(a["ms"]); med = ms[len(ms) // 2] if ms else 0
        print(f"CMP {m}: trials={a['trials']} success={a['success']} requests={a['requests']} bytes={a['bytes']} rejudgments={a['rejudgments']} medianMs={med}", flush=True)
    print("CMP_DONE", flush=True)

# ---------------------------------------------------------------- fault phase
def phase_FAULT():
    init_state()
    out = {}
    # F1 wrong instance
    r = post({"action": "goal-run", "instanceId": "boot-deadbeef", "owner": OWNER, "runId": "fault-x", "hwnd": STATE["hwnd"],
              "recipe": "gym-enter-v1", "trigger": "door", "success": "inside", "maxInputs": 1})
    out["F1_wrong_instance"] = err_code(r)
    # F2 unknown status id
    out["F2_unknown_status"] = err_code(goal_status("nope-1"))
    # F3 id conflict + identical resend returns saved result
    setup_at_door()
    r1 = goal_run("fault-conflict", timeout=40, deadlineMs=8000, withinMs=2000)
    out["F3_first"] = (r1.get("data") or {}).get("state") if r1.get("ok") else err_code(r1)
    r2 = goal_run("fault-conflict", timeout=40, deadlineMs=9000, withinMs=2000)
    out["F3_conflict"] = err_code(r2)
    r3 = goal_run("fault-conflict", timeout=40, deadlineMs=8000, withinMs=2000)
    out["F3_resend_same"] = (r3.get("data") or {}).get("state") if r3.get("ok") else err_code(r3)
    # F4 busy + cancel
    holder = {}
    def run_a():
        holder["resp"] = goal_run("fault-busy-a", timeout=40, deadlineMs=12000, withinMs=1500)
    th = threading.Thread(target=run_a); th.start()
    time.sleep(1.0)
    out["F4_second_run"] = err_code(goal_run("fault-busy-b", timeout=20, deadlineMs=3000, withinMs=1000))
    out["F4_hold_during"] = err_code(post({"action": "hold", "key": "E", "ms": 80, "hwnd": STATE["hwnd"], "owner": OWNER}))
    cr = goal_cancel("fault-busy-a")
    out["F4_cancel_state"] = (cr.get("data") or {}).get("state")
    th.join(timeout=20)
    ra = holder.get("resp") or {}
    out["F4_run_a_result"] = (ra.get("data") or {}).get("state") if ra.get("ok") else err_code(ra)
    sta = goal_status("fault-busy-a")
    out["F4_status_a"] = (sta.get("data") or {}).get("state")
    # F5 acting watch conflict
    post({"action": "watch", "watches": [{"det": "door", "then": ["E"], "expect": {"det": "inside", "withinMs": 2000}}], "owner": OWNER})
    out["F5_acting_watch"] = err_code(goal_run("fault-watch", timeout=20, deadlineMs=3000, withinMs=1000))
    post({"action": "watch", "watches": [], "owner": OWNER})
    record({"cond": "fault", "trial": 0, "pass": True, "faults": dict(out), "stage": "F1-F5"})
    # F6 STOP file while the figure coasts in
    stop_results = []
    for k in range(3):
      try:
        new_round()
        d = STATE["door"]
        assert go_stopped(d[0], d[1] + 200, 20), "stop-test align failed"
        holder2 = {}
        def run_s():
            holder2["resp"] = goal_run(f"fault-stop-{k}", timeout=40, deadlineMs=9000, withinMs=2000, settleMs=250)
        post({"action": "keydown", "key": "W", "hwnd": STATE["hwnd"], "owner": OWNER})
        th2 = threading.Thread(target=run_s); th2.start()
        subprocess.run(SSH + ["powershell -NoProfile -Command \"[IO.File]::WriteAllText('D:\\strata-work\\goal-agent\\STOP','stop')\""], capture_output=True, timeout=60)
        th2.join(timeout=30)
        subprocess.run(SSH + ["cmd /c del D:\\strata-work\\goal-agent\\STOP"], capture_output=True, timeout=60)
        post({"action": "keyup", "key": "W", "hwnd": STATE["hwnd"], "owner": OWNER})
      except Exception as e:
        stop_results.append({"error": str(e)[:80]}); continue
      if True:
        rs = holder2.get("resp") or {}
        stt = (rs.get("data") or {}).get("state") if rs.get("ok") else {"GOAL_ABORTED": "aborted", "GOAL_UNCONFIRMED": "unconfirmed", "GOAL_TIMEOUT": "timeout"}.get(err_code(rs), err_code(rs))
        inp = (rs.get("data") or {}).get("inputs") if rs.get("ok") else (rs.get("detail") or {}).get("inputs")
        stop_results.append({"state": stt, "inputs": inp, "gymUses": [x.get("result") for x in uses(STATE["round"])]})
    out["F6_stop_injections"] = stop_results
    # F7 restart: instance changes, old instance refused
    old = STATE["instance"]
    subprocess.run(SSH + ["schtasks /end /tn AronaGoalAgent"], capture_output=True, timeout=60)
    time.sleep(2.0)
    subprocess.run(SSH + ["schtasks /run /tn AronaGoalAgent"], capture_output=True, timeout=60)
    time.sleep(4.0)
    st = post({"action": "status"})
    new_inst = st["data"]["instanceId"]
    out["F7_instance_changed"] = (old, new_inst, old != new_inst)
    r = post({"action": "goal-status", "instanceId": old, "owner": OWNER, "runId": "fault-conflict"})
    out["F7_old_instance_status"] = err_code(r)
    STATE["instance"] = new_inst
    record({"cond": "fault", "trial": 0, "pass": True, "faults": out})
    print("FAULT " + json.dumps(out)[:1200], flush=True)
    print("FAULT_DONE", flush=True)


def phase_ARM2():
    """Arm the 'inside' detector via shadow trial + review (needed so C7 can register a plain watch on it)."""
    init_state()
    post({"action": "watch", "watches": [{"det": "inside", "shadow": True}], "owner": OWNER})
    for k in range(3):
        new_round()
        d = STATE["door"]
        assert go_stopped(d[0], d[1], 24), f"arm2 park {k}"
        post({"action": "hold", "key": "E", "ms": 80, "hwnd": STATE["hwnd"], "owner": OWNER})
        time.sleep(0.5)
    time.sleep(0.5)
    rv = post({"action": "detector-review", "id": "inside", "all": "real", "minReal": 2})
    print("inside review:", json.dumps(rv.get("data") or rv.get("error"))[:200], flush=True)
    post({"action": "watch", "watches": [], "owner": OWNER})
    lst = post({"action": "detector-list"})
    print("detectors:", json.dumps(lst.get("data"))[:400], flush=True)
    print("ARM2_DONE", flush=True)


def phase_FAULT2():
    init_state()
    out = {}
    # F1 recheck: wrong instance must carry the GOAL_INSTANCE_CHANGED code on both verbs
    r = post({"action": "goal-run", "instanceId": "boot-deadbeef", "owner": OWNER, "runId": "fault2-x", "hwnd": STATE["hwnd"],
              "recipe": "gym-enter-v1", "trigger": "door", "success": "inside", "maxInputs": 1})
    out["F1_run_code"] = r.get("code") or err_code(r)
    r = post({"action": "goal-status", "instanceId": "boot-deadbeef", "owner": OWNER, "runId": "fault2-x"})
    out["F1_status_code"] = r.get("code") or err_code(r)
    # F4 fixed: figure at spawn (no prompt) so run A stays armed
    new_round()
    holder = {}
    def run_a():
        holder["resp"] = goal_run("fault2-busy-a", timeout=40, deadlineMs=12000, withinMs=1500)
    th = threading.Thread(target=run_a); th.start()
    time.sleep(1.2)
    out["F4_second_run"] = err_code(goal_run("fault2-busy-b", timeout=20, deadlineMs=3000, withinMs=1000))
    out["F4_hold_during"] = err_code(post({"action": "hold", "key": "E", "ms": 80, "hwnd": STATE["hwnd"], "owner": OWNER}))
    cr = goal_cancel("fault2-busy-a")
    out["F4_cancel_state"] = (cr.get("data") or {}).get("state")
    th.join(timeout=20)
    ra = holder.get("resp") or {}
    out["F4_run_a_result"] = (ra.get("data") or {}).get("state") if ra.get("ok") else err_code(ra)
    sta = goal_status("fault2-busy-a")
    out["F4_status_a"] = (sta.get("data") or {}).get("state")
    out["F4_a_inputs"] = (sta.get("data") or {}).get("inputs")
    # F7 restart: instance changes; old instance refused with the code
    old = STATE["instance"]
    subprocess.run(SSH + ["schtasks /end /tn AronaGoalAgent"], capture_output=True, timeout=60)
    time.sleep(2.0)
    subprocess.run(SSH + ["schtasks /run /tn AronaGoalAgent"], capture_output=True, timeout=60)
    time.sleep(4.0)
    st = post({"action": "status"})
    new_inst = st["data"]["instanceId"]
    out["F7_instance_changed"] = (old, new_inst, old != new_inst)
    r = post({"action": "goal-status", "instanceId": old, "owner": OWNER, "runId": "fault2-busy-a"})
    out["F7_old_instance_code"] = r.get("code") or err_code(r)
    STATE["instance"] = new_inst
    record({"cond": "fault2", "trial": 0, "pass": True, "faults": out})
    print("FAULT2 " + json.dumps(out)[:900], flush=True)
    print("FAULT2_DONE", flush=True)


if __name__ == "__main__":
    ph = sys.argv[1] if len(sys.argv) > 1 else "setup"
    phases = {"setup": phase_setup, "C1": phase_C1, "C2": phase_C2, "C3": phase_C3, "C4": phase_C4,
              "C4b": phase_C4b, "C5": phase_C5, "C6": phase_C6, "C7": phase_C7, "C8": phase_C8, "CMP": phase_CMP, "FAULT": phase_FAULT, "ARM2": phase_ARM2, "FAULT2": phase_FAULT2}
    if ph in phases:
        phases[ph]()
    else:
        print("unknown phase", ph)
