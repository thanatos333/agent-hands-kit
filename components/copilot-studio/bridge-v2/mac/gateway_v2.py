#!/usr/bin/env python3
"""Mac Bridge gateway v2 for Agent Hands Kit (Bravo) — PREPARED, NOT DEPLOYED.

Drop-in replacement for ~/tools/mac-bridge/gateway.py, to be installed only
through the bridge switchover procedure (see ../SWITCHOVER.md). Same runtime
shape as v1: pure standard library, 127.0.0.1:8765, Bearer auth, control.json
gate, /health without auth.

Changes vs v1 (BRIDGE-UX.md priorities 1 and 2):
- External tool names carry the mac_ prefix and are translated to internal
  operation ids through the FIXED table below. The control gate judges by
  internal id only; unknown external names are rejected; no suffix matching.
  (In v1, mac_status bypassed the gate because extra tools were dispatched
  before the gate check; in v2 only mac_control_status is exempt.)
- mac_observe returns the agent snapshot; with {"since": <rev>} it returns a
  bridge-side delta instead: the Mac agent has no native delta
  (NOT_SUPPORTED_ON_MACOS), so successive snapshots are compared here.
  Delta entries are capped (8 entries / 1000 chars, then more=true).
  An empty delta never claims success.
- The generic passthrough keeps the name mac_request and is classified as a
  management-profile tool in the manifest, not a daily one.

Config (environment): MAC_BRIDGE_DIR (default ~/tools/mac-bridge),
MAC_BRIDGE_PORT (default 8765).
"""
import hmac
import importlib.util
import json
import os
import platform
import socket
import sys
import threading
from datetime import datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HOME = os.path.expanduser("~")
BRIDGE_DIR = os.environ.get("MAC_BRIDGE_DIR", os.path.join(HOME, "tools", "mac-bridge"))
PORT = int(os.environ.get("MAC_BRIDGE_PORT", "8765"))
KEY_PATH = os.path.join(BRIDGE_DIR, "api-key.txt")
CONTROL_PATH = os.path.join(BRIDGE_DIR, "control.json")
LOG_DIR = os.path.join(BRIDGE_DIR, "logs")
WRAPPER_PATH = os.path.join(HOME, "tools", "ahk-mcp", "ahk_mcp.py")

os.makedirs(LOG_DIR, exist_ok=True)
_log_lock = threading.Lock()


def log(msg):
    try:
        line = f"{datetime.now().isoformat(timespec='seconds')} {msg}\n"
        with _log_lock:
            path = os.path.join(LOG_DIR, "bridge-" + datetime.now().strftime("%Y%m%d") + ".log")
            with open(path, "a", encoding="utf-8") as f:
                f.write(line)
    except OSError:
        pass


def load_wrapper():
    spec = importlib.util.spec_from_file_location("ahk_mcp", WRAPPER_PATH)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


ahk = load_wrapper()

# ------------------------------------------------------------ fixed name table
# external name -> (internal op id, wrapper tool name or None for local tools)
NAME_TABLE = {
    "mac_control_status": ("control_status", None),
    "mac_status": ("status", None),
    "mac_observe": ("observe", None),          # snapshot + bridge-side delta
    "mac_screenshot": ("screenshot", "screenshot"),
    "mac_windows": ("windows", "windows"),
    "mac_click": ("click", "click"),
    "mac_double_click": ("double_click", "double_click"),
    "mac_right_click": ("right_click", "right_click"),
    "mac_key": ("key", "key"),
    "mac_paste": ("paste", "paste"),
    "mac_scroll": ("scroll", "scroll"),
    "mac_drag": ("drag", "drag"),
    "mac_move": ("move", "move"),
    "mac_focus": ("focus", "focus"),
    "mac_launch": ("launch", "launch"),
    "mac_step": ("step", "step"),
    "mac_request": ("request", "request"),
}
GATE_EXEMPT = {"control_status"}  # internal ids, judged after translation
DELTA_MAX_ENTRIES = 8
DELTA_MAX_CHARS = 1000


def read_api_key():
    with open(KEY_PATH, "r", encoding="utf-8") as f:
        return f.read().strip()


def gate_state():
    try:
        with open(CONTROL_PATH, "r", encoding="utf-8") as f:
            data = json.load(f)
        return str(data.get("state", "run")).lower(), str(data.get("message", ""))
    except Exception:  # noqa: BLE001
        return "run", ""


def text_result(text, is_error=False):
    return {"content": [{"type": "text", "text": text}], "isError": is_error}


def tool_control_status(_args):
    state, message = gate_state()
    return text_result(json.dumps({
        "device": "mac", "bridge": "mac-bridge",
        "host": socket.gethostname(),
        "state": state, "message": message}, ensure_ascii=False))


def tool_mac_status(_args):
    info = {"device": "mac", "bridge": "mac-bridge",
            "host": socket.gethostname(),
            "user": os.environ.get("USER", ""),
            "macos": platform.mac_ver()[0],
            "arch": platform.machine(),
            "python": platform.python_version()}
    try:
        info["agent"] = ahk.api({"action": "status"}, timeout=10)
    except Exception as e:  # noqa: BLE001
        info["agent_error"] = str(e)
    return text_result(json.dumps(info, ensure_ascii=False))


# ------------------------------------------------------------ bridge-side delta
class SnapshotStore:
    """Keeps the last snapshot per session so mac_observe can diff locally."""

    def __init__(self):
        self._lock = threading.Lock()
        self._rev = 0
        self._snaps = {}

    def register(self, snap):
        with self._lock:
            self._rev += 1
            self._snaps[self._rev] = snap
            for old in [r for r in self._snaps if r < self._rev - 7]:
                del self._snaps[old]
            return self._rev

    def get(self, rev):
        return self._snaps.get(rev)


STORE = SnapshotStore()


def _elements(snap):
    data = snap.get("data") if isinstance(snap, dict) else None
    if isinstance(data, dict):
        els = data.get("elements") or data.get("items") or []
    elif isinstance(snap, dict):
        els = snap.get("elements") or []
    else:
        els = []
    return els if isinstance(els, list) else []


def _identity(el):
    if isinstance(el, dict):
        if el.get("id"):
            return ("id", str(el["id"]))
        return ("sig", json.dumps([el.get("t"), el.get("n"), el.get("r")],
                                  ensure_ascii=False, sort_keys=True))
    return ("raw", str(el))


def diff_snapshots(old, new):
    old_by = {_identity(e): e for e in _elements(old)}
    new_by = {_identity(e): e for e in _elements(new)}
    changed = []
    for k, e in new_by.items():
        if k not in old_by:
            changed.append({"kind": "added", "element": e})
        elif json.dumps(old_by[k], sort_keys=True) != json.dumps(e, sort_keys=True):
            changed.append({"kind": "changed", "element": e})
    for k, e in old_by.items():
        if k not in new_by:
            changed.append({"kind": "removed", "element": e})
    return changed


def tool_observe(args):
    body = {"action": "snapshot"}
    if args.get("window"):
        body["window"] = args["window"]
    try:
        res = ahk.api(body, timeout=60)
    except Exception as e:  # noqa: BLE001
        return text_result(f"snapshot failed: {e}", is_error=True)
    rev = STORE.register(res)
    since = args.get("since")
    if since is None:
        s = json.dumps({"device": "mac", "rev": rev, "snapshot": res},
                       ensure_ascii=False)
        if len(s) > 100000:
            s = s[:100000] + "\n...[truncated]"
        return text_result(s, is_error=not res.get("ok", False))
    old = STORE.get(int(since))
    if old is None:
        return text_result(json.dumps({
            "device": "mac", "verdict": "unknown",
            "note": f"baseline rev {since} not held; call mac_observe without since"},
            ensure_ascii=False))
    changed = diff_snapshots(old, res)
    entries, total, more = [], 0, False
    for c in changed:
        s = json.dumps(c, ensure_ascii=False)
        if len(entries) >= DELTA_MAX_ENTRIES or total + len(s) > DELTA_MAX_CHARS:
            more = True
            break
        entries.append(c)
        total += len(s)
    if len(changed) > len(entries):
        more = True
    return text_result(json.dumps({
        "device": "mac", "base": int(since), "rev": rev,
        "changed": entries, "more": more,
        "note": "an empty delta does not by itself prove success"},
        ensure_ascii=False))


LOCAL_TOOLS = {"control_status": tool_control_status,
               "status": tool_mac_status,
               "observe": tool_observe}


def tool_defs():
    base = {t["name"]: t for t in ahk.TOOLS}
    defs = []
    for external, (internal, wrapper_name) in NAME_TABLE.items():
        if internal in LOCAL_TOOLS:
            schema = {"type": "object", "properties": {}}
            if internal == "observe":
                schema = {"type": "object", "properties": {
                    "window": {"type": "string"},
                    "since": {"type": "integer",
                              "description": "return only the bridge-side delta from this revision"}}}
            defs.append({"name": external,
                         "description": f"Bridge v2 (mac): {internal}.",
                         "inputSchema": schema})
        else:
            src = base.get(wrapper_name, {})
            defs.append({"name": external,
                         "description": src.get("description", ""),
                         "inputSchema": src.get("inputSchema",
                                                {"type": "object", "properties": {}})})
    return defs


def handle_rpc(msg):
    method = msg.get("method", "")
    mid = msg.get("id")
    if method == "tools/list":
        return {"jsonrpc": "2.0", "id": mid, "result": {"tools": tool_defs()}}
    if method == "tools/call":
        params = msg.get("params") or {}
        external = params.get("name", "")
        args = params.get("arguments") or {}
        entry = NAME_TABLE.get(external)
        if entry is None:
            return {"jsonrpc": "2.0", "id": mid, "result": text_result(
                f"UNKNOWN_TOOL: '{external}' is not a bridge v2 (mac) tool", is_error=True)}
        internal, wrapper_name = entry
        state, message = gate_state()
        if state == "stop" and internal not in GATE_EXEMPT:
            log(f"gate refused tool {external} (internal {internal})")
            return {"jsonrpc": "2.0", "id": mid, "result": text_result(
                "[CONTROL STATUS: stop] Operations have been stopped by the user. "
                "This call was refused and nothing was executed. "
                f"Operator message: {message or '(none)'} "
                "Do not retry other tools; you may call mac_control_status.",
                is_error=True)}
        if internal in LOCAL_TOOLS:
            try:
                result = LOCAL_TOOLS[internal](args)
            except Exception as e:  # noqa: BLE001
                result = text_result(f"tool error: {e}", is_error=True)
            return {"jsonrpc": "2.0", "id": mid, "result": result}
        # translate and forward to the wrapper under its own name
        fwd = json.loads(json.dumps(msg))
        fwd["params"]["name"] = wrapper_name
        return ahk.handle(fwd)
    return ahk.handle(msg)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_args):
        pass

    def _send_json(self, code, obj):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _authorized(self):
        try:
            key = read_api_key()
        except OSError:
            return False
        given = self.headers.get("Authorization", "")
        return hmac.compare_digest(given, "Bearer " + key)

    def do_GET(self):
        if self.path == "/health":
            state, _ = gate_state()
            self._send_json(200, {"ok": True, "bridge": "mac-bridge", "version": 2,
                                  "host": socket.gethostname(), "control_state": state})
            return
        if self.path == "/mcp":
            self._send_json(405, {"error": "method not allowed"})
            return
        self._send_json(404, {"error": "not found"})

    def do_POST(self):
        # Drain the request body FIRST, before any early return: on a
        # keep-alive connection (the Tailscale Funnel proxy reuses backend
        # connections), an unread body corrupts the framing of the next
        # request and surfaces as a spurious 400. (Found in the PC Bridge v2
        # production switchover, 2026-12-21; same latent bug as here.)
        try:
            length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            length = -1
        if length < 0 or length > 32 * 1024 * 1024:
            self._send_json(400, {"error": "bad content-length"})
            return
        raw = self.rfile.read(length) if length > 0 else b""
        if self.path != "/mcp":
            self._send_json(404, {"error": "not found"})
            return
        if not self._authorized():
            self._send_json(401, {"error": "unauthorized"})
            return
        try:
            msg = json.loads(raw.decode("utf-8"))
        except Exception as e:  # noqa: BLE001
            self._send_json(400, {"jsonrpc": "2.0", "id": None,
                                  "error": {"code": -32700, "message": f"parse error: {e}"}})
            return
        try:
            resp = handle_rpc(msg)
        except Exception as e:  # noqa: BLE001
            log(f"rpc error: {e}")
            resp = {"jsonrpc": "2.0", "id": msg.get("id"),
                    "error": {"code": -32603, "message": f"internal error: {e}"}}
        if resp is None:
            self.send_response(202)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        if isinstance(msg, dict) and msg.get("method") == "tools/call":
            log(f"tools/call {(msg.get('params') or {}).get('name')}")
        self._send_json(200, resp)


def main():
    try:
        read_api_key()
    except OSError as e:
        log(f"fatal: cannot read api key: {e}")
        sys.exit(1)
    server = ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
    log(f"mac-bridge v2 listening on 127.0.0.1:{PORT}")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
