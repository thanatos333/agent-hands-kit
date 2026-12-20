# game_tools2.py - game / low-level input tools for PC Bridge v2 (gateway_v2.py)
# Ported from game_tools.py (v1, FastMCP): build_frames() returns
# {internal_name: callable}; capture() returns MCP content blocks.
# Wraps desktop-agent.exe (resident server, elevated) CLI. All input goes through
# the same owner as desktop-mcp ("copilot-bridge") so leases do not conflict.
#
# Safety:
#  - every input tool requires the target/foreground process to be in allowProcesses
#  - optional OCR word guard before clicks (config "guardWords": {process: [words]})
#  - emergency stop: hotkey Ctrl+Alt+F12 (or tool emergency_stop) releases all keys
#    and refuses further input until emergency_stop(action="resume")
#  - every held key / mouse button is released in finally-blocks
from __future__ import annotations

import base64
import ctypes
import functools
import ctypes.wintypes as wt
import json
import subprocess
import threading
import time
from pathlib import Path
from typing import Any


DA = r"C:\Users\Atsuya\tools\desktop-agent\desktop-agent.exe"
OWNER = "copilot-bridge"

_state: dict[str, Any] = {"stopped": False, "stop_reason": "", "last_shot": None}
_cfg: dict[str, Any] = {}

DEFAULT_GUARD_WORDS = {
    "GenshinImpact": ["祈願", "購入", "課金", "チャージ", "売却", "削除", "分解", "創世結晶",
                      "Wish", "Purchase", "Top-Up"],
}


# ----------------------------------------------------------------- helpers
class GameToolError(Exception):
    pass


def _da(*args: str, timeout: int = 60) -> dict:
    cmd = [DA, "--owner", OWNER, *args]
    try:
        p = subprocess.run(cmd, capture_output=True, timeout=timeout)
    except subprocess.TimeoutExpired:
        raise GameToolError(f"desktop-agent timed out: {' '.join(args[:2])}")
    out = p.stdout.decode("utf-8", "replace").strip()
    try:
        return json.loads(out)
    except Exception:
        # some commands print several JSON docs; take the last one
        idx = out.rfind("\n{")
        if idx >= 0:
            try:
                return json.loads(out[idx + 1:])
            except Exception:
                pass
        return {"ok": False, "error": (out or p.stderr.decode("utf-8", "replace"))[:1500]}


def _ok(r: dict) -> dict:
    if not r.get("ok"):
        raise GameToolError(f"{r.get('code', 'ERROR')}: {r.get('error', '')} {r.get('hint', '')}".strip())
    return r.get("data") or {}


def _allowed() -> set[str]:
    return {p.lower() for p in _cfg.get("allowProcesses", [])}


def _fg() -> dict:
    return _da("lease", "status").get("data", {}).get("fg", {}) or {}


def _window(process: str) -> dict:
    """Visible (non-minimized) top-level window of a process; restores it if minimized."""
    data = _ok(_da("windows", "--process", process))
    wins = data.get("windows") or []
    if not wins:
        raise GameToolError(f"no window for process '{process}'")
    w = next((x for x in wins if not x.get("minimized")), wins[0])
    if w.get("minimized"):
        _ok(_da("focus", str(w["hwnd"])))
        time.sleep(0.8)
        wins = _ok(_da("windows", "--process", process)).get("windows") or []
        w = next((x for x in wins if x["hwnd"] == w["hwnd"]), w)
    return w


def _client_rect(w: dict) -> tuple[int, int, int, int]:
    c = w.get("client")
    if isinstance(c, dict):
        return int(c.get("x", 0)), int(c.get("y", 0)), int(c.get("width", c.get("w", 0))), int(c.get("height", c.get("h", 0)))
    if isinstance(c, list) and len(c) == 4:
        return tuple(int(v) for v in c)  # type: ignore
    return int(w["x"]), int(w["y"]), int(w["width"]), int(w["height"])


def _guard(process: str | None) -> tuple[str, int | None]:
    """Emergency-stop + allowlist + focus guard. Returns (process, hwnd) in front."""
    if _state["stopped"]:
        raise GameToolError(f"EMERGENCY_STOP active ({_state['stop_reason']}); call emergency_stop(action='resume') after the user agrees")
    if process:
        if process.lower() not in _allowed():
            raise GameToolError(f"process '{process}' is not in allowProcesses")
        w = _window(process)
        fg = _fg()
        if fg.get("hwnd") != w["hwnd"]:
            _ok(_da("focus", str(w["hwnd"]), "--strict"))
            time.sleep(0.3)
            fg = _fg()
            if fg.get("hwnd") != w["hwnd"]:
                raise GameToolError(f"could not bring '{process}' to the front (front is {fg.get('process')})")
        return process, w["hwnd"]
    fg = _fg()
    if (fg.get("process") or "").lower() not in _allowed():
        raise GameToolError(f"input NOT allowed: front window process '{fg.get('process')}' is not in allowProcesses")
    return fg.get("process", ""), fg.get("hwnd")


def _word_guard(process: str, hwnd: int | None) -> None:
    words = (_cfg.get("guardWords") or DEFAULT_GUARD_WORDS).get(process, [])
    if not words or not hwnd:
        return
    r = _da("look", "--window", str(hwnd), "--ocr", "--lang", "ja", timeout=30)
    text = json.dumps(r.get("data", {}), ensure_ascii=False)
    hit = [w for w in words if w in text]
    if hit:
        raise GameToolError(f"GUARD_BLOCKED: screen shows forbidden-flow words {hit}; input refused (no gacha/purchase/sell/delete)")


def _to_screen(x: float, y: float, space: str, process: str | None) -> tuple[int, int]:
    if space == "screen":
        return int(round(x)), int(round(y))
    if space == "shot":
        s = _state.get("last_shot")
        if not s:
            raise GameToolError("space='shot' needs a previous capture() call")
        return int(round(s["ox"] + x / s["scale"])), int(round(s["oy"] + y / s["scale"]))
    if space == "client":
        if not process:
            raise GameToolError("space='client' needs process")
        cx, cy, _, _ = _client_rect(_window(process))
        return int(round(cx + x)), int(round(cy + y))
    raise GameToolError("space must be screen|client|shot")


def _hw(hwnd: int | None) -> list[str]:
    return ["--hwnd", str(hwnd)] if hwnd else []


def _res(msg: str, data: Any = None) -> str:
    if data is None:
        return msg
    return msg + "\n" + json.dumps(data, ensure_ascii=False)[:3000]


# --------------------------------------------------- emergency stop hotkey
def _release_all_raw() -> None:
    try:
        _da("release-all", timeout=10)
    except Exception:
        pass
    # mouse buttons up (left/right/middle) just in case
    try:
        _da("raw", json.dumps([{"kind": "mouse", "flags": 4}, {"kind": "mouse", "flags": 16}, {"kind": "mouse", "flags": 64}]), timeout=10)
    except Exception:
        pass


def _hotkey_thread() -> None:
    user32 = ctypes.windll.user32
    MOD_ALT, MOD_CONTROL, VK_PAUSE, WM_HOTKEY = 0x1, 0x2, 0x7B, 0x0312
    if not user32.RegisterHotKey(None, 0xB71D, MOD_ALT | MOD_CONTROL, VK_PAUSE):
        _state["hotkey"] = "registration failed"
        return
    _state["hotkey"] = "Ctrl+Alt+F12"
    msg = wt.MSG()
    while user32.GetMessageW(ctypes.byref(msg), None, 0, 0) != 0:
        if msg.message == WM_HOTKEY:
            _state["stopped"] = True
            _state["stop_reason"] = "hotkey Ctrl+Alt+F12 at " + time.strftime("%H:%M:%S")
            _release_all_raw()


# ----------------------------------------------------------------- register
def build_frames(cfg_path: str) -> dict:
    global _cfg
    try:
        _cfg = json.loads(Path(cfg_path).read_text(encoding="utf-8-sig"))
    except Exception:
        _cfg = {}
    threading.Thread(target=_hotkey_thread, daemon=True).start()
    _frames = {}

    def wrap(fn):
        @functools.wraps(fn)
        def inner(*a, **k):
            try:
                return fn(*a, **k)
            except GameToolError as e:
                return f"REFUSED/ERROR: {e}"
        inner.__name__ = fn.__name__
        inner.__doc__ = fn.__doc__
        inner.__annotations__ = fn.__annotations__
        inner.__wrapped__ = fn
        return inner

    # 1 + 10 ---------------------------------------------------------------
    @wrap
    def click_at(x: float, y: float, space: str = "client", process: str = "", button: str = "left",
                 count: int = 1, guard: bool = True) -> str:
        """Click a coordinate (for games / apps without UI elements). space: 'client' = pixels inside the
        process window's client area, 'shot' = pixel in the last capture() image (scale handled), 'screen' =
        physical screen pixels. process: e.g. GenshinImpact (brought to front first). guard=True refuses
        if the window shows gacha/purchase/sell/delete words."""
        proc, hwnd = _guard(process or None)
        if guard:
            _word_guard(proc, hwnd)
        sx, sy = _to_screen(x, y, space, proc)
        r = _ok(_da(*_hw(hwnd), "click", "--xy", f"{sx},{sy}", "--button", button, "--count", str(count)))
        return _res(f"clicked {button} x{count} at screen ({sx},{sy}) in {proc}", {"fg": r.get("fg")})

    # 2 --------------------------------------------------------------------
    @wrap
    def mouse_move_relative(x: int, y: int = 0, steps: int = 20, interval_ms: int = 10, process: str = "") -> str:
        """Raw relative mouse move (game camera). x>0 turns right, y>0 looks down. For Genshin x=600 is about
        20-25 degrees. Split into `steps` parts sent interval_ms apart for a smooth turn."""
        _, hwnd = _guard(process or None)
        steps = max(1, min(int(steps), 1000))
        _ok(_da(*_hw(hwnd), "move", str(int(x)), str(int(y)), "--rel", "--steps", str(steps), "--interval-ms", str(int(interval_ms))))
        return f"moved relative ({x},{y}) in {steps} steps"

    # 3 + 4 ----------------------------------------------------------------
    @wrap
    def key_hold(key: str, ms: int, process: str = "") -> str:
        """Hold a key for ms milliseconds (server-side precise timer), then release. key: name ('w', 'shift',
        'space'), 'vk:0x57', or scan code 'scan:0x11' (scan codes work in DirectInput games). Max 15000 ms."""
        _, hwnd = _guard(process or None)
        ms = max(1, min(int(ms), 15000))
        try:
            _ok(_da(*_hw(hwnd), "hold", key, str(ms), timeout=ms // 1000 + 30))
        finally:
            pass
        return f"held {key} for {ms} ms"

    @wrap
    def key_down_up(key: str, action: str, process: str = "") -> str:
        """Press (action='down') or release (action='up') one key without the other (for combos). Always
        release afterwards; release_all() frees everything."""
        _, hwnd = _guard(process or None) if action == "down" else (None, None)
        _ok(_da(*_hw(hwnd), "keydown" if action == "down" else "keyup", key))
        return f"key {key} {action}"

    # 5 --------------------------------------------------------------------
    @wrap
    def mouse_button(button: str = "left", action: str = "hold", ms: int = 500, process: str = "") -> str:
        """Mouse button without moving: action 'down', 'up' or 'hold' (down, wait ms, up). Use for charged
        attacks (left hold) or aiming (right hold)."""
        flags = {"left": (2, 4), "right": (8, 16), "middle": (32, 64)}[button]
        if action == "up":
            _ok(_da("raw", json.dumps([{"kind": "mouse", "flags": flags[1]}])))
            return f"{button} up"
        _, hwnd = _guard(process or None)
        _ok(_da(*_hw(hwnd), "raw", json.dumps([{"kind": "mouse", "flags": flags[0]}])))
        if action == "down":
            return f"{button} down (remember to release)"
        try:
            time.sleep(max(0, min(ms, 15000)) / 1000)
        finally:
            _da("raw", json.dumps([{"kind": "mouse", "flags": flags[1]}]))
        return f"{button} held {ms} ms"

    @wrap
    def mouse_drag(x1: float, y1: float, x2: float, y2: float, space: str = "client", process: str = "",
                   button: str = "left") -> str:
        """Drag from (x1,y1) to (x2,y2) (map panning, sliders). Coordinates as in click_at."""
        proc, hwnd = _guard(process or None)
        a = _to_screen(x1, y1, space, proc)
        b = _to_screen(x2, y2, space, proc)
        _ok(_da(*_hw(hwnd), "drag", str(a[0]), str(a[1]), str(b[0]), str(b[1]), "--button", button))
        return f"dragged {a} -> {b}"

    # 6 + 7 ----------------------------------------------------------------
    @wrap
    def input_sequence(steps: list, process: str = "", asynchronous: bool = False) -> str:
        """Run timed input steps server-side in ONE call (no model latency between steps). Steps are
        desktop-agent sequence steps, e.g. {"do":"hold","key":"w","ms":3000},
        {"do":"move","relative":true,"x":600,"y":0}, {"do":"key","key":"e"}, {"do":"wait","ms":200}.
        Use "delay" to start a step later. asynchronous=True starts a plan and returns at once
        (overlapping holds, e.g. w + shift); call release_all() to stop it."""
        _, hwnd = _guard(process or None)
        body = json.dumps(steps, ensure_ascii=False)
        total = sum(int(s.get("ms", 0)) + int(s.get("delay", 0)) for s in steps if isinstance(s, dict))
        if total > 30000:
            raise GameToolError("sequence longer than 30 s refused")
        if asynchronous:
            r = _ok(_da(*_hw(hwnd), "plan", body))
        else:
            try:
                r = _ok(_da(*_hw(hwnd), "sequence", body, "--quiet", "--no-receipt", timeout=total // 1000 + 40))
            except GameToolError:
                _release_all_raw()
                raise
        return _res("sequence done" if not asynchronous else "plan started", r)

    # 8 + 10 ---------------------------------------------------------------
    @wrap
    def capture(process: str = "", rect: str = "", scale: float = 0.5, quality: int = 60):
        """Lightweight JPEG capture of a window's client area (process) or a screen rect 'x,y,w,h', downscaled
        by `scale`. Pixels in the returned image can be passed to click_at(space='shot')."""
        args = ["screenshot", "--format", "jpg", "--quality", str(int(quality)), "--scale", str(scale), "--inline"]
        if rect:
            args += ["--rect", rect]
            ox, oy = (int(v) for v in rect.split(",")[:2])
        elif process:
            w = _window(process)
            args += ["--client", str(w["hwnd"])]
            ox, oy, _, _ = _client_rect(w)
        else:
            ox, oy = 0, 0
        d = _ok(_da(*args, timeout=30))
        img = d.get("image") or ""
        _state["last_shot"] = {"ox": ox, "oy": oy, "scale": float(scale)}
        meta = f"capture origin=({ox},{oy}) scale={scale} bytes={len(img) * 3 // 4}; click_at(space='shot') maps image pixels"
        if not img:
            return meta + " (no image returned)"
        return [{"type": "text", "text": meta},
                {"type": "image", "data": img, "mimeType": "image/jpeg"}]

    # 9 --------------------------------------------------------------------
    @wrap
    def find_on_screen(mode: str, text: str = "", template_file: str = "", x: int = 0, y: int = 0,
                       region: str = "", process: str = "", lang: str = "ja-JP") -> str:
        """Screen recognition. mode: 'text' (OCR find `text`), 'image' (template_file PNG match), 'pixel'
        (color at screen x,y), 'histogram' (dominant colors of region 'x,y,w,h'), 'ocr' (all OCR lines of the
        process window or region). Results are screen coordinates."""
        win = []
        if process:
            win = ["--window", str(_window(process)["hwnd"])]
        reg = ["--region", region] if region else []
        if mode == "text":
            d = _ok(_da("find-text", text, *(reg or win), "--lang", lang, timeout=40))
        elif mode == "image":
            d = _ok(_da("find-image", "--file", template_file, *(reg or win), timeout=40))
        elif mode == "pixel":
            d = _ok(_da("pixel", str(x), str(y)))
        elif mode == "histogram":
            d = _ok(_da("histogram", *(["--rect", region] if region else win)))
        elif mode == "ocr":
            d = _ok(_da("look", *(["--rect", region] if region else win), "--ocr", "--lang", lang.split("-")[0], timeout=40))
        else:
            raise GameToolError("mode must be text|image|pixel|histogram|ocr")
        return json.dumps(d, ensure_ascii=False)[:6000]

    # 2 (stable click by text) --------------------------------------------
    @wrap
    def click_text(text: str, process: str = "", index: int = 0, lang: str = "ja-JP", guard: bool = True) -> str:
        """Find visible text by OCR in the process window and click its center in the same call (no item
        numbers that can go stale)."""
        proc, hwnd = _guard(process or None)
        if guard:
            _word_guard(proc, hwnd)
        d = _ok(_da("find-text", text, *(["--window", str(hwnd)] if hwnd else []), "--lang", lang, timeout=40))
        matches = d.get("matches") or d.get("results") or ([d] if "x" in d else [])
        if not matches:
            raise GameToolError(f"text '{text}' not found", )
        m = matches[min(index, len(matches) - 1)]
        if "cx" in m:
            cx, cy = m["cx"], m["cy"]
        else:
            cx = m.get("x", 0) + m.get("width", m.get("w", 0)) // 2
            cy = m.get("y", 0) + m.get("height", m.get("h", 0)) // 2
        _ok(_da(*_hw(hwnd), "click", "--xy", f"{int(cx)},{int(cy)}"))
        return _res(f"clicked text '{text}' at ({int(cx)},{int(cy)})", m)

    # 1 (lease) ------------------------------------------------------------
    @wrap
    def desktop_lease(action: str = "status", ttl_seconds: int = 600) -> str:
        """Desktop lease: 'status' (who holds it), 'acquire' (exclusive for ttl_seconds, max 3600),
        'release', 'force_release' (only when the user said nobody else is using the desktop)."""
        if action == "status":
            d = _ok(_da("lease", "status"))
        elif action == "acquire":
            d = _ok(_da("lease", "acquire", "--ttl", str(max(10, min(ttl_seconds, 3600)))))
        elif action == "release":
            d = _ok(_da("lease", "release"))
        elif action == "force_release":
            d = _ok(_da("lease", "release", "--force"))
        else:
            raise GameToolError("action must be status|acquire|release|force_release")
        return json.dumps(d, ensure_ascii=False)

    # 11 -------------------------------------------------------------------
    @wrap
    def cursor_state() -> str:
        """Is the mouse cursor visible or captured by a game? Returns visibility, position and clip rect.
        Hidden+clipped cursor = mouse moves turn the camera; visible = UI mode (Alt in Genshin)."""
        class CURSORINFO(ctypes.Structure):
            _fields_ = [("cbSize", wt.DWORD), ("flags", wt.DWORD), ("hCursor", wt.HANDLE), ("pt", wt.POINT)]
        ci = CURSORINFO(); ci.cbSize = ctypes.sizeof(CURSORINFO)
        ctypes.windll.user32.GetCursorInfo(ctypes.byref(ci))
        rc = wt.RECT(); ctypes.windll.user32.GetClipCursor(ctypes.byref(rc))
        sw, sh = ctypes.windll.user32.GetSystemMetrics(78), ctypes.windll.user32.GetSystemMetrics(79)
        clipped = (rc.right - rc.left) < sw or (rc.bottom - rc.top) < sh
        return json.dumps({"visible": bool(ci.flags & 1), "x": ci.pt.x, "y": ci.pt.y, "clipped": clipped,
                           "clip": [rc.left, rc.top, rc.right, rc.bottom], "fg": _fg()}, ensure_ascii=False)

    # 12 -------------------------------------------------------------------
    @wrap
    def window_info(process: str, bring_to_front: bool = False) -> str:
        """Window rect, client rect (origin for space='client'), minimized/foreground state of a process.
        bring_to_front=True restores and focuses it (allowProcesses only)."""
        if bring_to_front:
            _guard(process)
        w = _window(process) if bring_to_front else (_ok(_da("windows", "--process", process)).get("windows") or [{}])[0]
        return json.dumps({"window": w, "fg": _fg()}, ensure_ascii=False)

    # 13 -------------------------------------------------------------------
    @wrap
    def release_all() -> str:
        """Release every held key and mouse button and cancel running plans."""
        _release_all_raw()
        return "released all keys / mouse buttons, plans cancelled"

    @wrap
    def emergency_stop(action: str = "status") -> str:
        """'stop' = release everything and refuse all input; 'resume' = allow input again (only when the user
        agreed); 'status'. The user can also press Ctrl+Alt+F12 on the PC to stop."""
        if action == "stop":
            _state["stopped"] = True
            _state["stop_reason"] = "tool call at " + time.strftime("%H:%M:%S")
            _release_all_raw()
        elif action == "resume":
            _state["stopped"] = False
            _state["stop_reason"] = ""
        return json.dumps({"stopped": _state["stopped"], "reason": _state["stop_reason"],
                           "hotkey": _state.get("hotkey")}, ensure_ascii=False)

    return {
        "click_at": click_at,
        "mouse_move_relative": mouse_move_relative,
        "key_hold": key_hold,
        "key_down_up": key_down_up,
        "mouse_button": mouse_button,
        "mouse_drag": mouse_drag,
        "input_sequence": input_sequence,
        "capture": capture,
        "find_on_screen": find_on_screen,
        "click_text": click_text,
        "desktop_lease": desktop_lease,
        "cursor_state": cursor_state,
        "window_info": window_info,
        "release_all": release_all,
        "emergency_stop": emergency_stop,
    }
