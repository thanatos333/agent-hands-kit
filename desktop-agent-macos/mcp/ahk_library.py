"""Local, bounded navigation templates. No executable code or saved UI text."""
import hashlib
import json
import sqlite3
import time
from contextlib import closing, contextmanager
from copy import deepcopy


def digest(value):
    data = json.dumps(value, sort_keys=True, separators=(",", ":")).encode()
    return hashlib.sha256(data).hexdigest()[:24]


def short(code):
    """Alternating positive checks and operations. Never evaluate user code."""
    if not isinstance(code, str) or len(code) > 4096:
        raise ValueError("expected <=4096 character navigation code")
    parts = [item.strip() for item in code.split("|")]
    if not (3 <= len(parts) <= 17 and len(parts) % 2 and all(parts)):
        raise ValueError("use Before|ctrl+f|After with 1..8 actions")

    def check(token):
        if token.startswith("w:"):
            return {"window": token[2:]}
        if token.startswith("@"):
            x, y, rgb, *tol = token[1:].split(",")
            return {"pixel": [int(x), int(y), rgb, *map(int, tol)]}
        return {"uiaText": token.removeprefix("u:")}

    steps = []
    for i in range(1, len(parts), 2):
        action = parts[i]
        before = check(parts[i-1])
        if action == "click" or action.startswith("scroll:"):
            if "pixel" not in before:
                raise ValueError("pointer needs @x,y,#RRGGBB before action")
            x, y = before["pixel"][:2]
            step = dict(do="click", x=x, y=y)
            if action != "click":
                step.update(do="scroll", delta=int(action[7:]))
        elif action.startswith("tab:"):
            step = dict(do="select", name=action[4:])
        else:
            step = dict(do="key", chord=action)
        steps.append(dict(step, precond=before, expect=check(parts[i+1])))
    return steps


def template(steps, key, values=None):
    # Only allowlisted, validated navigation steps reach the encoder.
    # Substitute UI strings and use window-relative physical coordinates.
    result = deepcopy(steps)
    labels = []
    x, y = key[4:6]
    if values is None:
        x, y = -x, -y

    def slot(text):
        if values is not None:
            if type(text) is not int or not 0 <= text < len(values):
                raise ValueError("missing label for template slot")
            return values[text]
        if text not in labels:
            labels.append(text)
        return labels.index(text)

    for step in result:
        for field in ("precond", "expect"):
            cond = step[field]
            for name in sorted(cond):
                if name == "pixel":
                    cond[name][0] += x
                    cond[name][1] += y
                else:
                    cond[name] = slot(cond[name])
        if "name" in step:
            step["name"] = slot(step["name"])
        if "x" in step:
            step["x"] += x
            step["y"] += y
    return result, len(labels)


class Library:
    def __init__(self, path):
        self.path = path

    @contextmanager
    def connect(self):
        self.path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        with closing(sqlite3.connect(self.path, timeout=0.1)) as db, db:
            db.execute("CREATE TABLE IF NOT EXISTS skills(id TEXT PRIMARY KEY, scope TEXT, spec TEXT, ts INTEGER)")
            db.execute("CREATE TABLE IF NOT EXISTS routes(id TEXT PRIMARY KEY, ms REAL, failure REAL, ts INTEGER)")
            yield db

    def save(self, key, steps):
        spec, count = template(steps, key)
        scope = digest(key[2:4])
        entry = dict(steps=spec, slots=count, size=key[6:8])
        sid = digest((scope, entry))
        with self.connect() as db:
            db.execute("INSERT OR REPLACE INTO skills VALUES (?,?,?,?)",
                       (sid, scope, json.dumps(entry), time.time_ns()))
            db.execute("DELETE FROM skills WHERE id IN (SELECT id FROM skills ORDER BY ts DESC LIMIT -1 OFFSET 128)")
        return sid

    def lookup(self, sid=None):
        with self.connect() as db:
            if sid is None:
                return [{"id": k, "steps": len(json.loads(s)["steps"]), "slots": json.loads(s)["slots"]}
                        for k, s in db.execute("SELECT id,spec FROM skills ORDER BY ts DESC")]
            row = db.execute("SELECT scope,spec FROM skills WHERE id=?", (sid,)).fetchone()
        if row is None:
            raise ValueError("unknown template")
        return row[0], json.loads(row[1])

    def bind(self, key, sid, values):
        scope, entry = self.lookup(sid)
        if scope != digest(key[2:4]) or entry["size"] != list(key[6:8]):
            raise ValueError("process/class or size changed")
        if not isinstance(values, list) or len(values) != entry["slots"] or not all(isinstance(v, str) for v in values):
            raise ValueError("supply fresh values in slot order")
        return template(entry["steps"], key, values)[0]

    def choose(self, key, options):
        ids = [digest((key[2:4], key[6:8], s)) for s in options]
        if len(set(ids)) != len(ids):
            raise ValueError("duplicate route")
        with self.connect() as db:
            history = dict((k, (ms, failure)) for k, ms, failure in db.execute("SELECT id,ms,failure FROM routes"))
        # Only on a new, explicitly requested task. Never trial a second action.
        def cost(i):
            if ids[i] not in history:
                return -1
            ms, failure = history[ids[i]]
            return ms + 10000 * failure
        index = min(range(len(options)), key=cost)
        return index, ids[index], ids[index] in history

    def record(self, rid, elapsed, ok):
        with self.connect() as db:
            db.execute("""INSERT INTO routes VALUES (?,?,?,?) ON CONFLICT(id) DO UPDATE SET
                ms=0.7*ms+0.3*excluded.ms, failure=0.7*failure+0.3*excluded.failure, ts=excluded.ts""",
                       (rid, elapsed, int(not ok), time.time_ns()))
            db.execute("DELETE FROM routes WHERE id IN (SELECT id FROM routes ORDER BY ts DESC LIMIT -1 OFFSET 512)")

    def purge(self, sid):
        with self.connect() as db:
            if sid == "all":
                db.execute("DELETE FROM skills")
                db.execute("DELETE FROM routes")
            else:
                db.execute("DELETE FROM skills WHERE id=?", (sid,))
