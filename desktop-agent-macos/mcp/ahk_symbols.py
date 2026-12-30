"""Small, supervised classifiers for fixed screen regions. No desktop input."""
from collections import Counter, OrderedDict
from functools import lru_cache
import json
import os
import re
import secrets
import time

import numpy as np
from PIL import Image

if __package__:
    from .ahk_adaptive import reply, require
    from .ahk_library import digest
else:
    from ahk_adaptive import reply, require
    from ahk_library import digest


UNKNOWN = "?"
MAX_PROFILES, MAX_LABELS, PER_LABEL = 32, 16, 12


def features(frame):
    # 49 intensity cells plus three channel means. Keep absolute brightness
    # so disabled controls and flat colour indicators remain distinguishable.
    tile = frame.resize((7, 7), Image.Resampling.BOX)
    return tile.convert("L").tobytes() + tile.resize((1, 1), Image.Resampling.BOX).tobytes()


def vector(data):
    x = np.frombuffer(data, dtype=np.uint8).astype(np.float32)
    x[49:] *= 3
    return x


def distill(groups):
    """Search a small fixed grammar x[i] or x[i]-x[j] for a binary split.
    Choose a maximum-gap cut on training data, then check unseen endpoints.
    """
    if len(groups) != 2 or min(map(len, groups)) < 3:
        return None
    i, j = np.triu_indices(52, 1)
    def candidates(x):
        return np.hstack((x, x[:, i] - x[:, j]))
    a, b = (candidates(x) for x in groups)
    best = None
    for left, right, order in ((a, b, (0, 1)), (b, a, (1, 0))):
        lo = left[:-1].max(0)
        hi = right[:-1].min(0)
        k = int(np.argmax(hi - lo))
        gap = float(hi[k] - lo[k])
        if gap < 16 or best and gap <= best[0]:
            continue
        cut = float(hi[k] + lo[k]) / 2
        if left[-1, k] > cut - gap/4 or right[-1, k] < cut + gap/4:
            continue
        pair = (k, None) if k < 52 else (int(i[k-52]), int(j[k-52]))
        best = gap, pair, cut, order
    return best


class Recognizer:
    def __init__(self, samples):
        self.exact = dict(samples)
        self.names = sorted(set(self.exact.values()) - {UNKNOWN})
        self.rule = None
        if len(self.names) < 2:
            return
        groups = [np.stack([vector(x) for x, y in samples if y == label]) for label in self.names]
        self.rule = distill(groups)
        # ||x-c||² = ||x||² + bias - weights @ x. Precompute the fixed terms.
        self.centres = np.stack([g.mean(0) for g in groups])
        self.weights = 2 * self.centres
        self.bias = (self.centres**2).sum(1)
        self.radii = np.array([min(20, max(7, np.sqrt(((g-c)**2).mean(1).max())*1.4))
                               for g, c in zip(groups, self.centres)])**2 * 52
        self.rejects = [vector(x) for x, y in samples if y == UNKNOWN]
        self.separation = float(((self.centres[0]-self.centres[1])**2).sum()) if self.rule else 0

    def classify(self, data):
        if data in self.exact:
            return self.exact[data], "exact"
        if len(self.names) < 2:
            return UNKNOWN, "cold"
        x = vector(data)
        if any((x-v) @ (x-v) <= 52*7**2 for v in self.rejects):
            return UNKNOWN, "reject"
        if self.rule:
            gap, (i, j), cut, order = self.rule
            value = x[i] if j is None else x[i]-x[j]
            k = order[int(value > cut)]
            # A single pixel cannot establish that the rest of the ROI is in scope.
            diff = x - self.centres[k]
            if abs(value-cut) < gap/4 or diff @ diff > min(self.radii[k], self.separation/9):
                return UNKNOWN, "reject"
            return self.names[k], "formula"
        d = (x @ x + self.bias) - self.weights @ x
        k = int(d.argmin())
        if d[k] > self.radii[k] or np.partition(d, 1)[1]-d[k] < 52*8**2:
            return UNKNOWN, "reject"
        return self.names[k], "linear"


@lru_cache(maxsize=32)
def prepared(samples):
    return Recognizer(samples)


def learn(samples, data, label):
    if (data, label) in samples:
        return samples
    rows = [(x, y) for x, y in samples if x != data]
    require(len(({y for _, y in rows} | {label}) - {UNKNOWN}) <= MAX_LABELS,
            "limit 16 states per profile")
    same = [x for x, y in rows if y == label]
    if len(same) >= PER_LABEL:
        rows.remove((same[0], label))
    return tuple(rows + [(data, label)])


class Profiles:
    """A single wrapper owns its current tickets. Store features, never full frames."""
    def __init__(self, agent):
        self.agent = agent
        self.pending = OrderedDict()
        self.memory = OrderedDict()
        self.persist = os.getenv("AHK_PERSIST") != "0"

    def load(self, name):
        if not self.persist:
            return sorted(self.memory) if name is None else self.memory.get(name)
        with self.agent.library.connect() as db:
            db.execute("CREATE TABLE IF NOT EXISTS symbols_v1(name TEXT PRIMARY KEY, body TEXT, ts INTEGER)")
            if name is None:
                return [row[0] for row in db.execute("SELECT name FROM symbols_v1 ORDER BY name")]
            row = db.execute("SELECT body FROM symbols_v1 WHERE name=?", (name,)).fetchone()
        return json.loads(row[0]) if row else None

    def save(self, name, item, previous):
        if not self.persist:
            require(not item or name in self.memory or len(self.memory) < MAX_PROFILES, "profile limit")
            self.memory.pop(name, None)
            if item:
                self.memory[name] = item
            return
        with self.agent.library.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            row = db.execute("SELECT body FROM symbols_v1 WHERE name=?", (name,)).fetchone()
            require((json.loads(row[0]) if row else None) == previous, "profile changed, read again")
            if item is None:
                db.execute("DELETE FROM symbols_v1 WHERE name=?", (name,))
            else:
                if not row:
                    require(db.execute("SELECT count(*) FROM symbols_v1").fetchone()[0] < MAX_PROFILES,
                            "profile limit, drop an unused profile")
                db.execute("INSERT OR REPLACE INTO symbols_v1 VALUES (?,?,?)",
                           (name, json.dumps(item, separators=(",", ":")), time.time_ns()))

    def ticket(self, name, scope, data, answer, source):
        key = secrets.token_hex(6)
        self.pending[key] = (time.monotonic(), name, scope, data, answer, source)
        if len(self.pending) > 32:
            self.pending.popitem(last=False)
        return key


def unpack(item):
    return tuple((bytes.fromhex(x), y) for x, y in item["samples"]) if item else ()


def pack(scope, samples, count=0):
    return dict(scope=scope, samples=[(x.hex(), y) for x, y in samples], count=count)


def summary(samples):
    model = prepared(samples)
    return dict(states=dict(Counter(y for _, y in samples)),
                method="formula" if model.rule else "linear" if len(model.names) >= 2 else "exact")


def handle(agent, args, m, capture, teacher):
    op = args["op"]
    if not hasattr(agent, "_profiles"):
        agent._profiles = Profiles(agent)
    store = agent._profiles
    if args == {"op": "profile"}:
        return reply(dict(profiles=store.load(None), persistent=store.persist))
    name = args.get("profile")
    require(isinstance(name, str) and re.fullmatch(r"[a-zA-Z0-9_-]{1,32}", name),
            "supply a short non-sensitive profile ID")
    allowed = {"op", "profile"} | {
        "teach": {"ticket", "label"}, "profile": set(), "drop": set(),
        "read": {"hwnd", "rect", "frames", "hz", "classId", "preview"}
    }[op]
    require(set(args) <= allowed, "unexpected field for " + op)
    m.update(profileKey=digest(name), persistent=store.persist)
    old = store.load(name)
    samples = unpack(old)
    if op == "profile":
        return reply(dict(exists=bool(old), profileKey=m["profileKey"], persistent=store.persist,
                          **summary(samples)))
    if op == "drop":
        store.save(name, None, old)
        store.pending = OrderedDict((k, v) for k, v in store.pending.items() if v[1] != name)
        prepared.cache_clear()
        return reply({"dropped": bool(old)})
    if op == "teach":
        label = args.get("label")
        require(isinstance(label, str) and re.fullmatch(r"[a-zA-Z0-9_-]{1,16}|[?]", label),
                "use a short state code or ? for a negative example")
        key = args.get("ticket")
        row = store.pending.get(key)
        require(row and row[1] == name and time.monotonic()-row[0] <= 120,
                "unknown or expired ticket, request a new read")
        _, _, scope, data, answer, source = row
        require(not old or old["scope"] == scope, "profile scope changed")
        require(source != "onnx", "use a separate manual profile for human labels")
        updated = learn(samples, data, label)
        store.save(name, pack(scope, updated), old)
        # Invalidate older tickets for the same compact vector after a correction.
        store.pending = OrderedDict((k, v) for k, v in store.pending.items() if v[1:4] != row[1:4])
        m.update(reviewed=1, judged=int(answer != UNKNOWN), wrong=int(answer not in (UNKNOWN, label)),
                 learned=int(updated != samples))
        return reply({"ok": True, **summary(updated)})

    hwnd, rect = args.get("hwnd"), args.get("rect")
    count, hz = args.get("frames", 1), args.get("hz", 15)
    category, preview = args.get("classId"), args.get("preview", False)
    require(type(hwnd) is int and hwnd > 0 and type(count) is int and 1 <= count <= 60 and
            type(hz) is int and 1 <= hz <= 30 and type(preview) is bool, "check hwnd, frames, hz, preview")
    require(isinstance(rect, list) and len(rect) == 4 and all(type(v) is int for v in rect)
            and min(rect[2:]) >= 7 and max(rect[2:]) <= 512, "use a physical 7..512 px rect")
    require(category is None or type(category) is int and category >= 0, "invalid classId")
    source = "manual" if category is None else "onnx"
    identity = teacher(category, None) if category is not None else None

    def window():
        wins = agent.checked({"action": "windows"}, m)["windows"]
        w = next((w for w in wins if w["hwnd"] == hwnd and w["foreground"] and
                  not w["minimized"] and not w.get("cloaked")), None)
        require(w and w.get("pid") and w.get("process") and w.get("className"), "focus the target first")
        return w

    win = window()
    x, y, w, h = rect
    rx, ry = x-win["x"], y-win["y"]
    require(rx >= 0 and ry >= 0 and rx+w <= win["width"] and ry+h <= win["height"],
            "rect outside target")
    scope = digest([win["process"], win["className"], win["width"], win["height"],
                    rx, ry, w, h, source, category, identity])
    require(not old or old["scope"] == scope, "window, region or teacher changed, use another profile")
    shared = os.name == "nt" and not os.getenv("AHK_API_URL") and os.getenv("AHK_SHARED_FRAME") != "0"
    m.update(frames=0, unknown=0, modelRuns=0, avoided=0, audits=0, disagreements=0, learned=0,
             sharedFrames=0, pngB64Bytes=0, provider=source, hz=hz if count > 1 else None)
    changes, times = [], []
    original = samples
    since = old["count"] if old else 0
    start = time.monotonic()
    for i in range(count):
        if i:
            time.sleep(max(0, tick + 1/hz - time.monotonic()))
        tick = time.monotonic()
        if i and tick-start >= 4:
            break
        _, frame, shared = capture(agent, win, rect, shared, True, m, need_bins=False)
        then = time.perf_counter_ns()
        data = features(frame)
        answer, route = prepared(samples).classify(data)
        times.append((time.perf_counter_ns()-then)/1000)
        m[route] = m.get(route, 0)+1
        if category is not None:
            if answer == UNKNOWN or agent.mode == "observe" or since >= 15:
                reference = teacher(category, frame)
                m["modelRuns"] += 1
                since = 0
                if answer != UNKNOWN and reference != UNKNOWN:
                    m["audits"] += 1
                    m["disagreements"] += int(answer != reference)
                if reference != UNKNOWN or answer != UNKNOWN:
                    # Colliding vectors cannot distinguish two teacher states. Keep
                    # those on the teacher path even after another confident label.
                    conflict = route == "exact" and reference != answer
                    updated = learn(samples, data, UNKNOWN if conflict else reference)
                    m["learned"] += int(updated != samples)
                    samples = updated
                answer = reference
            else:
                m["avoided"] += 1
                since += 1
        if not changes or changes[-1][1] != answer:
            changes.append([i, answer])
        m["frames"] += 1
        m["unknown"] += int(answer == UNKNOWN)
    end = window()
    require(all(win[k] == end[k] for k in ("pid", "className", "process", "x", "y", "width", "height")),
            "target moved or changed, discard burst")
    if category is not None:
        require(identity == teacher(category, None), "model changed, discard burst")
    if samples != original or old and since != old["count"]:
        store.save(name, pack(scope, samples, since), old)
    m.update(capturePx=w*h*m["frames"], changes=len(changes),
             sourcePx=w*h*m["frames"],
             localP95us=round(float(np.percentile(times, 95)), 1))
    result = {"state": answer}
    if count > 1:
        result.update(frames=m["frames"], changes=changes)
    if preview and source == "manual":
        result["ticket"] = store.ticket(name, scope, data, answer, source)
    if preview:
        import io
        import base64
        buf = io.BytesIO()
        frame.save(buf, "JPEG", quality=92)
        m.update(sentPx=w*h)
        return reply(result, base64.b64encode(buf.getvalue()).decode("ascii"))
    return reply(result)
