"""Opt-in Windows MCP policy for desktop-agent 1.16. No autonomous input."""
import base64
import io
import json
import math
import os
import re
import secrets
import sqlite3
import time
from collections import OrderedDict
from pathlib import Path

if __package__:
    from .ahk_library import Library, short
else:
    from ahk_library import Library, short

from PIL import Image, ImageChops


def compact(obj):
    return json.dumps(obj, ensure_ascii=False, separators=(",", ":"), sort_keys=True)


def reply(body, image=None, error=False):
    parts = [{"type": "text", "text": compact(body)}]
    if image:
        parts.append({"type": "image", "data": image, "mimeType": "image/jpeg"})
    return {"content": parts, "isError": error}


class Vision:
    """Compare with the last delivered source frame, never a predicted image."""
    def __init__(self, budget):
        self.budget = budget
        self.previous = None
        self.age = 0
        self.detail_key = None
        self.detail_left = 0

    def encode(self, shot, fg, force, metrics):
        x, y, sw, sh, w, h = (shot[k] for k in
                              ("x", "y", "srcWidth", "srcHeight", "width", "height"))
        key = (x, y, sw, sh, w, h, fg.get("hwnd"), fg.get("process"), fg.get("title"))
        image = shot["image"]
        metrics["sourcePx"] = w * h
        # Treat an explicit detail request after a compressed observation as
        # feedback for this viewport. Decay the extra context after three views.
        if force and self.previous and self.previous[0] == key:
            self.detail_key, self.detail_left = key, 3
        detail = self.detail_left > 0 and self.detail_key == key and not force
        budget = self.budget * (2 if detail else 1)
        metrics["budgetPx"] = None if force else budget
        same_scope = bool(not force and fg.get("hwnd") and self.previous
                          and self.previous[0] == key and self.age < 24)
        if same_scope and self.previous[2] == image:
            metrics.update(view="unchanged", sentPx=0, decodeSkipped=True)
            return {"view": "unchanged"}, None
        with Image.open(io.BytesIO(base64.b64decode(image, validate=True))) as src:
            if src.size != (w, h) or src.format != "JPEG":
                raise ValueError("unexpected frame")
            frame = src.convert("RGB")
        box = (0, 0, w, h)
        if same_scope:
            diff = ImageChops.difference(frame, self.previous[1]).getbbox()
            if diff is None:
                metrics.update(view="unchanged", sentPx=0)
                return {"view": "unchanged"}, None
            l, t, r, b = diff
            margin = 64 if detail else 16
            box = (max(l-margin, 0), max(t-margin, 0), min(r+margin, w), min(b+margin, h))
        l, t, r, b = box
        cropped = box != (0, 0, w, h)
        out = frame.crop(box) if cropped else frame
        if not force and out.width * out.height > budget:
            ratio = math.sqrt(budget / (out.width * out.height))
            out = out.resize((max(1, int(out.width*ratio)), max(1, int(out.height*ratio))),
                             Image.Resampling.BILINEAR)
        if out is not frame:
            buf = io.BytesIO()
            out.save(buf, "JPEG", quality=82)
            image = base64.b64encode(buf.getvalue()).decode("ascii")
        self.previous = (key, frame, shot["image"])
        if detail:
            self.detail_left -= 1
        self.age = self.age + 1 if cropped else 0
        mode = "crop" if cropped else "full"
        metrics.update(view=mode, sentPx=out.width * out.height)
        # Absolute screen mapping, including negative virtual desktop origins.
        return {"view": mode, "size": list(out.size),
                "origin": [x + l*sw/w, y + t*sh/h],
                "pixelScale": [(r-l)*sw/w/out.width, (b-t)*sh/h/out.height]}, image


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def inside(window, x, y):
    return (type(x) is int and type(y) is int and
            window["x"] <= x < window["x"] + window["width"] and
            window["y"] <= y < window["y"] + window["height"])


def validate_condition(cond, window):
    require(isinstance(cond, dict) and cond and set(cond) <= {"window", "uiaText", "pixel"},
            "use a positive window, uiaText or pixel check")
    for field, val in cond.items():
        if field == "pixel":
            require(isinstance(val, list) and len(val) in (3, 4) and inside(window, *val[:2])
                    and isinstance(val[2], str) and re.fullmatch("#[0-9a-fA-F]{6}", val[2])
                    and (len(val) == 3 or type(val[3]) is int and 0 <= val[3] <= 64),
                    "invalid pixel check")
        else:
            require(isinstance(val, str) and val.strip() and len(val) <= 200, "invalid condition")


# Restrict replay to guarded UI navigation. Never infer a send/save, reuse an
# element id, record typed payloads or accept nested request bodies.
NAV = {"tab", "shift+tab", "left", "right", "up", "down", "home", "end",
       "ctrl+tab", "ctrl+shift+tab", "ctrl+f", "ctrl+l", "esc"}


def compile_steps(steps, window):
    require(isinstance(steps, list) and 1 <= len(steps) <= 8, "expected 1..8 steps")
    result = []
    for step in steps:
        require(isinstance(step, dict), "expected step object")
        kind = step.get("do")
        args = {"key": {"chord"}, "select": {"name"}, "click": {"x", "y"}, "scroll": {"x", "y", "delta"}}
        require(kind in args and set(step) == args[kind] | {"do", "precond", "expect"},
                "use key/chord, click/x/y or scroll/x/y/delta, with precond and expect")
        before, after = step["precond"], step["expect"]
        validate_condition(before, window)
        validate_condition(after, window)
        require(before != after, "expect must describe a transition")
        if kind == "key":
            require(step["chord"] in NAV, "unsupported navigation chord")
        elif kind == "select":
            require(isinstance(step["name"], str) and step["name"].strip() and len(step["name"]) <= 200,
                    "supply exact tab name")
        else:
            require(inside(window, step["x"], step["y"]) and
                    before.get("pixel", [])[:2] == [step["x"], step["y"]],
                    "pointer input requires a matching pixel guard at the target")
            if kind == "scroll":
                require(type(step["delta"]) is int and 0 < abs(step["delta"]) <= 2400,
                        "invalid scroll delta")
        process = window["process"]
        # Check synchronously, then recheck hwnd at the next sequence boundary.
        # A postcondition already true cannot prove this input changed anything.
        result.append({"do": "checkpoint", **before, "process": process, "not": after})
        action = {k: v for k, v in step.items() if k != "precond"}
        if kind == "select":
            action = dict(do="click", selectTab=step["name"], tabHwnd=window["hwnd"])
        action.update(expect={**after, "process": process}, waitPolicy={"mode": "signal"})
        result.append(action)
    return result


class Adaptive:
    def __init__(self, api, path, mode="on", budget=320000):
        self.api, self.path, self.mode = api, Path(path), mode
        self.vision = Vision(budget)
        self.skills = OrderedDict()
        self.tail = None
        self.session = secrets.token_hex(5)
        self.boot = None

    def clear(self):
        self.skills.clear()
        self.tail = None
        self.vision = Vision(self.vision.budget)

    def call(self, body, m):
        m["http"] += 1
        return self.api(body)

    def measure(self, op, work):
        start = time.perf_counter()
        m = dict(ts=int(time.time()*1000), session=self.session, mode=self.mode,
                 op=op, http=0, sourcePx=0, sentPx=0)
        try:
            result = work(m)
        except Exception as exc:
            self.tail = self.vision.previous = None
            # Never retry if an HTTP response or a screenshot was lost.
            reason = str(exc) if type(exc) is ValueError and not m.get("submitted") else type(exc).__name__
            result = reply({"ok": False, "reason": reason, "inputMayHaveRun": bool(m.get("submitted")),
                            "retryAllowed": False}, error=True)
        m["ms"] = round((time.perf_counter()-start)*1000, 2)
        m["ok"] = not result["isError"]
        if m.get("prediction") == "pending":
            m["prediction"] = "unconfirmed"
        m["textBytes"] = len(result["content"][0]["text"].encode())
        m["imageB64Bytes"] = sum(len(p["data"]) for p in result["content"] if p["type"] == "image")
        try:
            self.path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
            with self.path.open("a", encoding="utf-8") as f:
                f.write(compact(m)+"\n")
        except OSError:
            result["content"].append({"type": "text", "text": "Adaptive metrics unavailable"})
        return result

    def visual(self, body, force=False):
        """Named step tools still submit exactly once. Catch nested step failures."""
        self.tail = None
        def run(m):
            m["submitted"] = body["action"] == "step"
            res = self.call(body, m)
            data = res.get("data") or {}
            if res.get("ok") is not True:
                self.vision.previous = None
                return reply(res, error=True)
            failed = bool(data.get("error") or (data.get("sequence") or {}).get("error"))
            info, image = self.vision.encode(data.get("shot", data), data.get("fg") or {},
                                             force or failed or self.mode == "observe", m)
            if failed:
                info.update(code=data.get("code"), failedAt=data.get("failedAt"), retryAllowed=False)
            return reply({"ok": not failed, **info}, image, failed)
        return self.measure(body["action"], run)

    @property
    def library(self):
        return Library(self.path.with_suffix(".sqlite3") if self.path.suffix.lower() != ".sqlite3" else self.path.with_suffix(".skills.sqlite3"))

    def tool(self, args):
        op = args.get("op")
        if op in ("list", "inspect"):
            self.tail = None
        if op == "inspect":
            item = self.skills.get(args.get("skill"))
            if not item:
                return reply({"error": "unknown skill"}, error=True)
            return reply({"hwnd": item["key"][0], "steps": item["steps"]})
        if op == "list":
            return reply({"skills": [{"id": k, "steps": len(v["steps"]), "streak": v["streak"]}
                                     for k, v in self.skills.items()]})
        if op == "forget":
            self.clear()
            return reply({"cleared": True})
        if op in ("library", "purge"):
            self.tail = None
            def manage(m):
                sid = args.get("template")
                if op == "library":
                    return reply(self.library.lookup(sid)[1] if sid else {"templates": self.library.lookup()})
                require(isinstance(sid, str) and sid, "supply template ID or all")
                self.library.purge(sid)
                self.clear()
                return reply({"cleared": True})
            return self.measure(op, manage)
        if op not in ("run", "replay", "short", "route", "bind"):
            return reply({"error": "see vision guide"}, error=True)
        return self.measure(op, lambda m: self.execute(args, m))

    def remember(self, key, steps, title, calls):
        sid = self.find(key, steps) or secrets.token_hex(6)
        prev = self.skills.get(sid)
        same = prev and prev["title"] == title
        self.skills[sid] = dict(key=key, steps=steps, title=title,
                                streak=prev["streak"]+1 if same else 1,
                                calls=max(calls, prev["calls"] if prev else 1))
        self.skills.move_to_end(sid)
        if len(self.skills) > 64:
            self.skills.popitem(last=False)
        return sid

    def find(self, key, steps):
        return next((k for k, v in self.skills.items() if v["key"] == key and v["steps"] == steps), None)

    def checked(self, body, m):
        res = self.call(body, m)
        require(res.get("ok") is True, "agent refused observation")
        return res["data"]

    def execute(self, args, m):
        replay = args["op"] == "replay"
        op = args["op"]
        fields = {"short": {"code"}, "replay": {"skill"}, "route": {"options"},
                  "bind": {"template", "values"}, "run": {"steps"}}
        require(set(args) == {"op", "hwnd"} | fields[op], "unexpected or missing field")
        hwnd = args["hwnd"]
        require(type(hwnd) is int and hwnd > 0, "bind a numeric hwnd")
        old = self.tail
        self.tail = None
        status = self.checked({"action": "status"}, m)
        require(status.get("serverVersion") == "1.16.0" and status.get("instanceId"),
                "requires Windows desktop-agent 1.16.0")
        if self.boot != status["instanceId"]:
            self.clear()
            old = None
            self.boot = status["instanceId"]
        require(not status.get("locked") and not status.get("stopFilePresent"), "agent stopped or locked")
        lookup = {"action": "windows"}
        if replay:
            skill = self.skills.get(args["skill"])
            require(skill and skill["key"][0] == hwnd, "unknown skill or wrong hwnd")
            lookup["process"] = skill["key"][2]
        window = next((w for w in self.checked(lookup, m)["windows"]
                       if w["hwnd"] == hwnd and w["foreground"] and not w["cloaked"]
                       and not w["minimized"]), None)
        require(window and window.get("process") and window.get("pid"), "target not in front")
        key = tuple(window[k] for k in ("hwnd", "pid", "process", "className", "x", "y",
                                         "width", "height", "title"))
        route_id = None
        if op == "bind":
            steps = self.library.bind(key, args["template"], args["values"])
            compile_steps(steps, window)
            sid = self.find(key, steps)
            if not sid:
                sid = self.remember(key, steps, None, 1)
                self.skills[sid]["streak"] = 0
            return reply({"ok": True, "skill": sid, "steps": steps, "input": False,
                          "next": "Verify labels, coordinates and intent, then replay explicitly."})
        if op == "short":
            steps = short(args["code"])
            m.update(shortBytes=len(args["code"].encode()), expandedBytes=len(compact(steps).encode()))
        elif op == "route":
            choices = args["options"]
            require(isinstance(choices, list) and 2 <= len(choices) <= 4, "use 2..4 equivalent routes")
            choices = [short(option) if isinstance(option, str) else [option] for option in choices]
            require(all(len(option) == 1 for option in choices), "one action per route")
            choices = [option[0] for option in choices]
            for option in choices:
                compile_steps([option], window)
                require(all(option[k] == choices[0][k] for k in ("precond", "expect")),
                        "routes need identical precond and expect")
            require(os.getenv("AHK_PERSIST") != "0", "route needs local history enabled")
            index, route_id, learned = self.library.choose(key, choices)
            steps = [choices[index]]
            m.update(route=steps[0]["do"], learned=learned, choice=index)
        elif replay:
            require(skill["key"] == key, "unknown skill or changed target; inspect before acting")
            steps = skill["steps"]
        else:
            steps = args["steps"]
        compiled = compile_steps(steps, window)
        sid = self.find(key, steps)
        previous = self.skills.get(sid)
        # Predict the verified transition and final foreground title only after
        # two identical successes. A miss demotes the path immediately.
        predict = bool(previous and previous["streak"] >= 2)
        m.update(steps=len(steps), prediction="pending" if predict else "cold",
                 skill=sid, submitted=True)
        prior_streak = previous["streak"] if previous else 0
        if previous:
            previous["streak"] = 0  # even a lost reply invalidates trust
        start = time.perf_counter()
        def record(ok):
            if route_id:
                m["routeMs"] = round((time.perf_counter()-start)*1000, 2)
                try:
                    self.library.record(route_id, m["routeMs"], ok)
                except (OSError, sqlite3.Error):
                    m["dbError"] = True
        try:
            res = self.call({"action": "sequence", "hwnd": hwnd, "steps": compiled,
                             "receipt": False, "quiet": True}, m)
        except Exception:
            record(False)
            raise
        data = res.get("data") or {}
        fg = data.get("fg") or {}
        detail = res.get("detail") or {}
        if not isinstance(detail, dict):
            detail = {}
        m["agentMs"] = data.get("totalMs", detail.get("totalMs"))
        if (res.get("ok") is not True or data.get("ok") is not True or data.get("error")
                or data.get("executed") != len(compiled) or data.get("dryRun")
                or fg.get("hwnd") != hwnd or fg.get("process") != window["process"]
                or not isinstance(fg.get("title"), str)):
            self.vision.previous = None
            record(False)
            if predict:
                m["prediction"] = "miss"
            m["failedAt"] = detail.get("failedAt")
            return reply({"ok": False, "code": res.get("code", "UNCONFIRMED"),
                          "failedAt": detail.get("failedAt"), "executed": detail.get("executed"),
                          "retryAllowed": False, "inputMayHaveRun": True}, error=True)
        record(True)
        title = fg["title"]
        hit = predict and previous["title"] == title
        if predict:
            m["prediction"] = "hit" if hit else "miss"
        if previous:
            previous["streak"] = prior_streak
        sid = self.remember(key, steps, title, 1)
        m["skill"] = sid
        out = {"ok": True, "skill": sid, "verified": len(steps), "prediction": m["prediction"]}
        if route_id:
            out.update(choice=index, route=m["route"], learned=learned)
        if replay:
            m["recordedCalls"] = previous["calls"]
        else:
            # Only fuse consecutive, explicitly checked chains in this session.
            now = time.monotonic()
            chain, start, calls = steps, key, 1
            if (old and now - old[0] < 30 and key == old[1]
                    and old[2][-1]["expect"] == steps[0]["precond"]
                    and len(old[2])+len(steps) <= 8):
                chain, start, calls = old[2]+steps, old[3], old[4]+1
                out["chain"] = self.remember(start, chain, title, calls)
                out["chainSteps"] = len(chain)
            self.tail = (now, key[:-1]+(title,), chain, start, calls)
        for field in ("skill", "chain"):
            item = self.skills.get(out.get(field))
            if item and item["streak"] == 2 and os.getenv("AHK_PERSIST") != "0":
                try:
                    name = "template" if field == "skill" else "chainTemplate"
                    out[name] = self.library.save(item["key"], item["steps"])
                    m["saved"] = m.get("saved", 0) + 1
                except (OSError, sqlite3.Error):
                    m["dbError"] = True
        # Every expectation still ran. Suppress only the extra visual read.
        if hit and self.mode == "on":
            m["view"] = "skipped"
            return reply(out)
        try:
            shot = self.checked({"action": "screenshot", "window": str(hwnd), "format": "jpg",
                                 "inline": True, "scale": 0.5, "quality": 80}, m)
            target = shot.get("fg") or {}
            require(target == fg, "foreground changed")
            info, image = self.vision.encode(shot, target, predict or self.mode == "observe", m)
        except Exception:
            self.vision.previous = self.tail = None
            for field in ("skill", "chain"):
                if field in out:
                    self.skills.pop(out.pop(field), None)
            out.pop("chainSteps", None)
            m["view"] = "unavailable"
            m["unconfirmedView"] = True
            return reply({**out, "view": "unavailable", "retryAllowed": False})
        return reply({**out, **info}, image)


def log_path():
    return Path(os.getenv("AHK_METRICS") or Path.home()/".agent-hands-kit"/"adaptive.jsonl")


def report(path):
    groups = {}
    if not path.exists():
        return []
    with path.open(encoding="utf-8") as stream:
        for line in stream:
            try:
                row = json.loads(line)
            except ValueError:
                continue
            if not isinstance(row, dict) or not all(k in row for k in ("mode", "op", "ms", "ok")):
                continue
            key = (row["mode"], row["op"], row.get("steps", 0), row.get("workers"),
                   row.get("provider"), row.get("transport"), row.get("route"), row.get("autoPace"),
                   row.get("toolCount"), row.get("hz"), row.get("profileKey"))
            group = groups.setdefault(key, dict(mode=key[0], op=key[1], steps=key[2], timings=[],
                                                successes=0, hits=0, misses=0, skippedShots=0,
                                                recordedCallDelta=0))
            if key[1] in ("symbol.read", "symbol.teach"):
                group.update(profileKey=key[10], provider=key[4], hz=key[9])
                for field in ("frames", "unknown", "exact", "linear", "formula", "reject", "cold",
                              "modelRuns", "avoided", "audits", "disagreements", "learned", "changes",
                              "judged", "reviewed", "wrong", "sharedFrames", "pngB64Bytes", "capturePx"):
                    if field in row:
                        group[field] = group.get(field, 0) + row[field]
                if "localP95us" in row:
                    group.setdefault("local", []).append(row["localP95us"])
            if row.get("dbError"):
                group["dbErrors"] = group.get("dbErrors", 0) + 1
            if row.get("saved"):
                group["saved"] = group.get("saved", 0) + row["saved"]
            if key[1] == "tools/list":
                group.update(toolCount=key[8], schemaBytes=row.get("schemaBytes"))
            if key[1] == "status":
                group["latest"] = {k: row[k] for k in ("momentHits", "momentFallbacks", "gpuTimeouts",
                                                      "cleanRegions", "lanes") if k in row}
            if key[1] == "route":
                group["route"] = key[6]
                group["learned"] = group.get("learned", 0) + int(row.get("learned", False))
                group["routeMs"] = round(group.get("routeMs", 0) + row.get("routeMs", 0), 2)
            if key[1] == "short":
                for field in ("shortBytes", "expandedBytes"):
                    group[field] = group.get(field, 0) + row.get(field, 0)
            if key[1] == "vision":
                group.update(transport=key[5], autoPace=key[7], hz=key[9])
                if "frameP95ms" in row:
                    group.setdefault("bursts", []).append(row["frameP95ms"])
                group.update(workers=key[3], provider=key[4])
                for field in ("frames", "lost", "wideScans", "modelRuns", "capturePx", "sharedFrames", "pngB64Bytes", "pacedFrames"):
                    group[field] = group.get(field, 0) + row.get(field, 0)
            group["timings"].append(row["ms"])
            group["successes"] += int(row["ok"])
            group["hits"] += row.get("prediction") == "hit"
            group["misses"] += row.get("prediction") == "miss"
            group["skippedShots"] += row.get("view") == "skipped"
            for name, value in (("unchanged", row.get("view") == "unchanged"),
                                ("crops", row.get("view") == "crop"),
                                ("missingViews", row.get("view") == "unavailable")):
                group[name] = group.get(name, 0) + int(value)
            if row["ok"]:
                group["recordedCallDelta"] += row.get("recordedCalls", 1) - 1
            for field in ("http", "sourcePx", "sentPx", "textBytes", "imageB64Bytes"):
                group[field] = group.get(field, 0) + row.get(field, 0)
    for group in groups.values():
        times = sorted(group.pop("timings"))
        if "local" in group:
            local = sorted(group.pop("local"))
            group["medianBurstLocalP95us"] = local[(len(local)-1)//2]
        if "bursts" in group:
            bursts = sorted(group.pop("bursts"))
            group["medianBurstFrameP95ms"] = bursts[(len(bursts)-1)//2]
        if group["sourcePx"]:
            group["capturedPixelReductionPct"] = round(100*(1-group["sentPx"]/group["sourcePx"]), 2)
        group.update(calls=len(times), p50ms=times[(len(times)-1)//2],
                     p95ms=times[math.ceil(len(times)*0.95)-1])
    return list(groups.values())


if __name__ == "__main__":
    print(json.dumps(report(log_path()), indent=2))
