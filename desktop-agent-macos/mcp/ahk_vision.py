"""Read-only, bounded Windows vision. No input generation or untrusted model paths."""
import base64
import io
import mmap
import uuid
import os
import secrets
import time
from concurrent.futures import ThreadPoolExecutor
from functools import lru_cache
from pathlib import Path

import numpy as np
from PIL import Image

if __package__:
    from .ahk_adaptive import reply, require, report
else:
    from ahk_adaptive import reply, require, report


def guide():
    return {
        "tools": "If compact, describe {} lists names, describe {name:'snapshot'} fetches a schema, call {name:'windows',args:{}} runs it. vision and adaptive stay direct.",
        "start": "windows -> foreground hwnd. screenshot(full=true,scale=1) for physical coordinates.",
        "compact": "adaptive short: {op:short,hwnd:12345,code:'Home|ctrl+f|Find panel|esc|Home'}. Labels are UIA checks.",
        "route": {"op":"route", "hwnd":12345, "options":["Home panel|ctrl+tab|Details panel",
                                                         "Home panel|tab:Details|Details panel"]},
        "rules": "Use only equivalent approved options, one will run. Checks: UIA label, w:title or @x,y,#RRGGBB. click/scroll:-120 need @. tab:Name selects a UIA tab.",
        "reuse": "adaptive library -> bind template on foreground hwnd with ordered values -> inspect -> replay. Bind never acts.",
        "native": "For authorized follow only: request watch with decisionMs,inputMs,ttlMs,releaseHeld=false. dxgiLive requires armed + reviewed anchor and requireHwnd. Read ADAPTIVE.md first.",
        "navigation": "adaptive run with hwnd + steps[{do,chord or x/y,precond,expect}]. "
                      "Inspect returned chain/skill, replay by ID on the same target. No consequential actions.",
        "visual": "Named views use origin + displayed * pixelScale. Request full for missing detail.",
        "recognition": {"op": "scan", "hwnd": 12345, "rect": [100, 100, 320, 180],
                        "targets": [[30, 20, 12, 12]], "frames": 10, "hz": 15},
        "boxes": "Replace example numbers. rect = screen x,y,w,h. targets = tight boxes within rect, "
                 "RELATIVE to its origin. First frame teaches each target. Use contrasting patches.",
        "symbols": "Fixed HUD/icon: vision read with profile, hwnd, rect. For training add preview=true, then teach with same profile, ticket and independently verified label. ? means unknown. Never authorize input from a guess.",
        "learn": "Optional classId on read learns local ONNX detected/quiet states. Keep scope fixed. Use op=profile to list IDs, add profile for counts. drop erases one profile.",
        "model": "Optional classId instead of or alongside boxes. Requires configured local YOLO11 ONNX.",
        "configured": bool(os.getenv("AHK_VISION_ONNX")),
        "fast": "For native tracking use an already calibrated color detector in the same area. "
                "vision shadow + detector ID, then vision status. No input. Expires in 5s.",
        "metrics": "vision report. Compare same work with workers=1 vs 2. Inspect p95 and missing targets.",
    }


def box(value, width, height):
    require(isinstance(value, list) and len(value) == 4 and all(type(x) is int for x in value),
            "expected integer [x,y,w,h]")
    x, y, w, h = value
    require(x >= 0 and y >= 0 and w >= 2 and h >= 2 and x+w <= width and y+h <= height,
            "box outside capture")
    return x, y, w, h


def bins(frame):
    # Shared 12-bit RGB feature map. Each worker reads the same frame.
    rgb = np.asarray(frame, dtype=np.uint16) >> 4
    return (rgb[:, :, 0] << 8) | (rgb[:, :, 1] << 4) | rgb[:, :, 2]


class Patch:
    """Estimate a foreground/background likelihood ratio from one labelled box."""
    def __init__(self, labels, rect, total):
        x, y, self.w, self.h = box(rect, labels.shape[1], labels.shape[0])
        area = self.w*self.h
        require(area <= labels.size//2, "leave background around each target")
        fg = np.bincount(labels[y:y+self.h, x:x+self.w].ravel(), minlength=4096)
        bg = total - fg
        # Equal class priors, one pseudo-observation to suppress rare colours.
        self.weights = (fg / (fg + (bg+1)*area/(labels.size-area) + 1)).astype(np.float32)
        self.xy = (x, y)

    def locate(self, labels, wide):
        # Search near the last confirmed box between lower-frequency global passes.
        w, h = self.w, self.h
        left = top = 0
        if not wide and self.xy is not None:
            x, y = self.xy
            left, top = max(0, x-2*w), max(0, y-2*h)
            labels = labels[top:y+3*h, left:x+3*w]
        integral = np.pad(self.weights[labels], ((1, 0), (1, 0))).cumsum(0, dtype=np.float64).cumsum(1)
        scores = (integral[h:, w:] - integral[:-h, w:] - integral[h:, :-w] + integral[:-h, :-w]) / (w*h)
        y, x = map(int, np.unravel_index(scores.argmax(), scores.shape))
        score = float(scores[y, x])
        scores[max(0, y-h+1):y+h, max(0, x-w+1):x+w] = -1
        if score < 0.60 or float(scores.max()) >= score - 0.05:
            self.xy = None
            return None
        self.xy = (left+x, top+y)
        return [left+x, top+y, w, h, round(score, 3)]


def model_identity():
    path = os.getenv("AHK_VISION_ONNX")
    require(path and Path(path).is_file(), "set AHK_VISION_ONNX to a trusted local YOLO11 detection model")
    info = Path(path).stat()
    return str(Path(path).resolve()), info.st_size, info.st_mtime_ns


def model():
    return load_model(model_identity())


@lru_cache(maxsize=1)
def load_model(identity):
    path = identity[0]
    try:
        import onnxruntime as ort
    except ImportError:
        raise ValueError("install onnxruntime-directml or omit classId") from None
    opt = ort.SessionOptions()
    opt.enable_mem_pattern = False
    opt.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    opt.intra_op_num_threads = 1
    providers = [p for p in ("DmlExecutionProvider", "CPUExecutionProvider") if p in ort.get_available_providers()]
    session = ort.InferenceSession(path, sess_options=opt, providers=providers)
    inp = session.get_inputs()[0]
    require(inp.shape == [1, 3, 640, 640] and inp.type == "tensor(float)",
            "export static 640 RGB FP32, batch 1, nms=False")
    return session


def predictions(session, frame, category):
    scale = min(640/frame.width, 640/frame.height)
    size = tuple(max(1, round(d*scale)) for d in frame.size)
    dx, dy = ((640-n)//2 for n in size)
    tile = Image.new("RGB", (640, 640), (114,)*3)
    tile.paste(frame.resize(size, Image.Resampling.BILINEAR), (dx, dy))
    arr = np.ascontiguousarray(np.asarray(tile, dtype=np.float32).transpose(2, 0, 1)[None] / 255)
    preds = session.run(None, {session.get_inputs()[0].name: arr})[0]
    require(preds.ndim == 3 and preds.shape[0] == 1 and preds.shape[2] == 8400
            and 0 <= category < preds.shape[1]-4, "expected raw [1,4+classes,8400], valid classId")
    return preds[0], dx, dy, scale


def detect(session, frame, category):
    rows, dx, dy, scale = predictions(session, frame, category)
    idx = rows[4+category].argmax()
    score = float(rows[4+category, idx])
    x, y, w, h = map(float, rows[:4, idx])
    if not (0.5 <= score <= 1 and all(np.isfinite([x, y, w, h])) and w > 0 and h > 0):
        return None
    x0, y0 = max(0, round((x-w/2-dx)/scale)), max(0, round((y-h/2-dy)/scale))
    x1, y1 = min(frame.width, round((x+w/2-dx)/scale)), min(frame.height, round((y+h/2-dy)/scale))
    return [x0, y0, x1-x0, y1-y0, round(score, 3)] if x1 > x0 and y1 > y0 else None


def teacher(category, frame):
    if frame is None:
        return model_identity()
    rows, _, _, _ = predictions(model(), frame, category)
    score = float(rows[4+category].max())
    if 0.90 <= score <= 1:
        return "detected"
    return "quiet" if 0 <= score <= 0.05 else "?"


def shared_features(shot, w, h, need_image, need_bins=True):
    # The reader never writes the mapping. A mapping created on a wrong
    # session or after eviction is empty, so it fails the 16-byte ID check.
    uid = uuid.UUID(hex=shot["sharedFrame"])
    with mmap.mmap(-1, 16 + 4*w*h, tagname="Local\\AHK-"+uid.hex, access=mmap.ACCESS_READ) as mem:
        if mem[:16] != uid.bytes_le:
            raise OSError("expired mapping")
        pixels = np.ndarray((h, w, 4), np.uint8, mem, offset=16)
        try:
            labels = bins(pixels[:, :, 2::-1]) if need_bins else None
            image = None
            if need_image:
                with memoryview(mem)[16:] as payload:
                    image = Image.frombytes("RGB", (w, h), payload, "raw", "BGRX", 0, 1)
            return labels, image
        finally:
            del pixels


def capture(agent, win, rect, shared, need_image, m, need_bins=True):
    hwnd, w, h = win["hwnd"], rect[2], rect[3]
    body = dict(action="screenshot", rect=rect, format="png", scale=1, inline=True, save=False)
    if shared:
        body.update(sharedFrame=True, hwnd=hwnd)
    shot = agent.checked(body, m)
    fg = shot.get("fg", {})
    require(fg.get("hwnd") == hwnd and fg.get("process") == win["process"]
            and [shot[k] for k in ("x", "y", "srcWidth", "srcHeight")] == rect,
            "scope changed, discard frame")
    if shared and "sharedFrame" in shot:
        try:
            labels, image = shared_features(shot, w, h, need_image, need_bins)
            m["sharedFrames"] += 1
            return labels, image, True
        except (OSError, BufferError, ValueError):
            # One read-only fallback, with a fresh scope check.
            m["mappingMiss"] = True
            return capture(agent, win, rect, False, need_image, m, need_bins)
    m["pngB64Bytes"] += len(shot["image"])
    with Image.open(io.BytesIO(base64.b64decode(shot["image"], validate=True))) as src:
        require(src.size == (w, h), "capture size changed")
        frame = src.convert("RGB")
    return (bins(frame) if need_bins else None), frame, False


class Pace:
    def __init__(self, hz):
        self.base = self.period = 1/hz
        self.still = self.fast = self.busy = 0
        self.previous = None

    def update(self, boxes, seconds):
        positions = tuple(tuple(b[:4]) if b else None for b in boxes)
        self.still = self.still + 1 if positions == self.previous and all(positions) else 0
        self.previous = positions
        self.busy = self.busy + 1 if seconds > 0.8*self.period else 0
        self.fast = self.fast + 1 if seconds < 0.5*self.period else 0
        if self.busy >= 2 or self.still >= 4:
            self.period = min(max(self.base, 0.2), self.base*3, self.period*1.5)
            self.still = self.busy = self.fast = 0
        elif self.fast >= 2 and not self.still:
            self.period = self.base
            self.fast = 0
        return self.period


def scan(agent, args, m):
    hwnd = args.get("hwnd")
    count, hz, workers = (args.get(k, v) for k, v in (("frames", 1), ("hz", 15), ("workers", 2)))
    require(type(hwnd) is int and hwnd > 0 and all(type(v) is int for v in (count, hz, workers))
            and 1 <= count <= 60 and 1 <= hz <= 30 and workers in (1, 2), "check hwnd/frames/hz/workers")
    rect = args.get("rect")
    require(isinstance(rect, list) and len(rect) == 4 and all(type(v) is int for v in rect)
            and min(rect[2:]) >= 2 and rect[2]*rect[3] <= 1048576, "use a physical rect up to 1 Mi pixels")
    seeds = args.get("targets", [])
    category = args.get("classId")
    require(isinstance(seeds, list) and len(seeds) <= 4 and (seeds or category is not None)
            and (category is None or type(category) is int and category >= 0), "supply 1..4 boxes or classId")
    session = model() if category is not None else None
    windows = agent.checked({"action": "windows"}, m)["windows"]
    win = next((w for w in windows if w["hwnd"] == hwnd and w["foreground"] and not w["minimized"]), None)
    require(win, "focus the intended window first")
    left, top, width, height = rect
    box([left-win["x"], top-win["y"], width, height], win["width"], win["height"])
    lanes = min(workers, len(seeds) + int(session is not None))
    patches, times, follower = [], [], None
    m.update(workers=lanes, frames=0, lost=0, modelRuns=0, wideScans=0,
             provider=session.get_providers()[0] if session else "histogram")
    shared = os.name == "nt" and not os.getenv("AHK_API_URL") and os.getenv("AHK_SHARED_FRAME") != "0"
    auto = args.get("autoPace", True)
    require(type(auto) is bool, "autoPace is boolean")
    pace = Pace(hz)
    m.update(autoPace=auto, pacedFrames=0, sharedFrames=0, pngB64Bytes=0)
    start = next_wide = time.monotonic()
    with ThreadPoolExecutor(max_workers=lanes) as pool:
        for i in range(count):
            if i:
                time.sleep(max(0, tick + pace.period - time.monotonic()))
            tick = time.monotonic()
            if i and tick-start >= 4:
                break
            wide = tick >= next_wide
            labels, frame, shared = capture(agent, win, rect, shared, bool(session and wide), m)
            if wide:
                next_wide = tick + 1/15
                m["wideScans"] += 1
            jobs, offset = [], int(session is not None)
            if session and wide:
                jobs.append((0, detect, (session, frame, category)))
                m["modelRuns"] += 1
            if seeds or session:
                labels.flags.writeable = False
                if not i and seeds:
                    total = np.bincount(labels.ravel(), minlength=4096)
                    patches = [Patch(labels, seed, total) for seed in seeds]
                if session and not wide and follower is not None:
                    jobs.append((0, follower.locate, (labels, False)))
                jobs.extend((j+offset, p.locate, (labels, wide)) for j, p in enumerate(patches))
            results = [None]*(offset+len(seeds))
            if lanes > 1 and len(jobs) > 1:
                pending = [(j, pool.submit(fn, *params)) for j, fn, params in jobs]
                for j, future in pending:
                    results[j] = future.result()
            else:
                for j, fn, params in jobs:
                    results[j] = fn(*params)
            # Only a fresh model hit can seed the local tracker. A missed
            # detection clears the target. Never return an old box.
            if session and wide:
                follower = None
                if results[0]:
                    _, _, w, h, _ = results[0]
                    if min(w, h) >= 2 and w*h <= labels.size//2:
                        follower = Patch(labels, results[0][:4], np.bincount(labels.ravel(), minlength=4096))
            if session and not wide and not results[0]:
                follower = None
            m["lost"] += results.count(None)
            m["frames"] += 1
            elapsed = time.monotonic()-tick
            times.append(elapsed*1000)
            if auto and i+1 < count:
                m["pacedFrames"] += int(pace.update(results, elapsed) > pace.base)
    m.update(frameP95ms=round(float(np.percentile(times, 95)), 2),
             capturePx=width*height*m["frames"], hz=hz,
             transport="shared" if m["sharedFrames"] == m["frames"] else "mixed" if m["sharedFrames"] else "png")
    return reply({"ok": True, "origin": [left, top], "boxes": results, "modelSampled": bool(session and wide),
                  **{k: m[k] for k in ("provider", "frames", "workers", "lost", "frameP95ms", "modelRuns", "transport", "pacedFrames")},
                  "next": "boxes are relative xywh+score. Null means missing or unsampled. Verify before input."})


def vision(agent, args):
    op = args.get("op", "guide")
    if op == "guide":
        return reply(guide())
    if op == "report":
        return reply(report(agent.path))
    if op in ("read", "teach", "profile", "drop"):
        if __package__:
            from .ahk_symbols import handle
        else:
            from ahk_symbols import handle
        return agent.measure("symbol." + op, lambda m: handle(agent, args, m, capture, teacher))
    if op == "scan":
        return agent.measure("vision", lambda m: scan(agent, args, m))
    if op in ("shadow", "status"):
        def native(m):
            state = agent.checked({"action": "watch-status"}, m)
            if op == "status":
                stats = state.get("autoColor") or {}
                for k in ("gpuScores", "checks", "momentHits", "momentFallbacks", "gpuTimeouts"):
                    m[k] = stats.get(k, 0)
                m["cleanRegions"] = state.get("cleanRegions", 0)
                m["lanes"] = list((state.get("lanes") or {}).values())
                return reply({k: state.get(k) for k in ("vision", "cleanRegions", "dxgiLive", "lanes", "backoffMs", "dxgiShadow", "autoColor", "tracks", "intervalMs", "dxgiErrors", "dxgiLastError")})
            require(state.get("watches") == [], "existing watch active, inspect status instead")
            det = args.get("detector")
            require(isinstance(det, str) and det.strip(), "supply a calibrated color detector ID")
            watch = dict(det=det, id="vision-"+secrets.token_hex(4), shadow=True, edge=True,
                         trackMs=10, ttlMs=5000, saveFrames=False)
            result = agent.call({"action": "watch", "watches": [watch], "add": True}, m)
            if result.get("ok") is not True:
                return reply(result, error=True)
            return reply({"watch": watch["id"], "next": "vision status within 5s. Shadow only, no input."})
        return agent.measure(op, native)
    return reply({"error": "try vision with op=guide"}, error=True)
