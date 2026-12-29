#!/usr/bin/env python3
"""Agent Hands Kit MCP wrapper.

Exposes the desktop-agent (AHK) HTTP API on 127.0.0.1:8791 as MCP tools
over stdio, so Claude desktop sessions (including cowork/remote sessions
whose Linux VM has no route to the host) can operate the PC desktop.

The API token is read from the agent's own token.txt on this machine and
never leaves it. Protocol: newline-delimited JSON-RPC (MCP stdio).

Works with the Windows desktop-agent and with the macOS desktop-agent
(desktop-agent-macos, same HTTP protocol). With no environment variables set,
behaviour on Windows is the same as before. Optional settings:

  AHK_API_URL        full API URL (default http://127.0.0.1:<DESKTOP_AGENT_PORT or 8791>/)
  AHK_TOKEN_PATH     token file (default <DESKTOP_AGENT_DIR>/token.txt; without that
                     %USERPROFILE%\\tools\\desktop-agent\\token.txt on Windows,
                     ~/tools/desktop-agent/token.txt elsewhere)
  AHK_LAUNCH         "local" (start the program here; default on Windows) or
                     "server" (the agent's launch action; default elsewhere, e.g. macOS)
  AHK_ADAPTIVE       "1" or "observe" enables the Windows extension (see ADAPTIVE.md)
  AHK_SCREEN_SIZE    e.g. "2560x1440", only used in the screenshot note
                     (default 2560x1440 on Windows; elsewhere the size the agent reports)
"""
import json
import os
import shlex
import subprocess
import sys
import urllib.request

IS_WINDOWS = os.name == "nt"


def _env(name):
    v = os.environ.get(name, "").strip()
    return v or None


def _api_url():
    url = _env("AHK_API_URL")
    if url:
        return url if url.endswith("/") else url + "/"
    port = _env("DESKTOP_AGENT_PORT")
    if port and port.isdigit():
        return f"http://127.0.0.1:{port}/"
    return "http://127.0.0.1:8791/"


def _token_path():
    p = _env("AHK_TOKEN_PATH")
    if p:
        return os.path.expanduser(os.path.expandvars(p))
    base = _env("DESKTOP_AGENT_DIR")
    if base:
        return os.path.join(os.path.expanduser(os.path.expandvars(base)), "token.txt")
    if IS_WINDOWS:
        return os.path.expandvars(r"%USERPROFILE%\tools\desktop-agent\token.txt")
    return os.path.join(os.path.expanduser("~"), "tools", "desktop-agent", "token.txt")


API_URL = _api_url()
TOKEN_PATH = _token_path()
LAUNCH_MODE = (_env("AHK_LAUNCH") or ("local" if IS_WINDOWS else "server")).lower()
SCREEN_SIZE = _env("AHK_SCREEN_SIZE") or ("2560x1440" if IS_WINDOWS else None)
LOG_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "ahk-mcp.log")

_token = None


def log(msg):
    try:
        with open(LOG_PATH, "a", encoding="utf-8") as f:
            f.write(msg + "\n")
    except OSError:
        pass


def get_token():
    global _token
    if _token is None:
        with open(TOKEN_PATH, "r", encoding="utf-8") as f:
            _token = f.read().strip()
    return _token


def api(body, timeout=120):
    data = json.dumps(body).encode("utf-8")
    req = urllib.request.Request(
        API_URL,
        data=data,
        headers={"X-Token": get_token(), "Content-Type": "application/json"},
        method="POST",
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


ADAPTIVE = None
if _env("AHK_ADAPTIVE") in ("1", "observe"):
    if __package__:
        from .ahk_adaptive import Adaptive, log_path
    else:
        from ahk_adaptive import Adaptive, log_path

    ADAPTIVE = Adaptive(api, log_path(), "on" if _env("AHK_ADAPTIVE") == "1" else "observe")


def text_result(text, is_error=False):
    return {"content": [{"type": "text", "text": text}], "isError": is_error}


def api_text(body, timeout=120):
    """Call the API and render the JSON result as text."""
    try:
        res = api(body, timeout=timeout)
    except Exception as e:  # noqa: BLE001
        return text_result(f"AHK request failed: {e}", is_error=True)
    ok = res.get("ok", False)
    return text_result(json.dumps(res, ensure_ascii=False), is_error=not ok)


def tool_status(_args):
    return api_text({"action": "status"})


def tool_windows(_args):
    return api_text({"action": "windows"})


def tool_screenshot(args):
    scale = args.get("scale", 0.5)
    body = {
        "action": "screenshot",
        "scale": scale,
        "format": "jpeg",
        "quality": 70,
        "inline": True,
    }
    if ADAPTIVE:
        return ADAPTIVE.visual(body, force=args.get("full", False))
    try:
        res = api(body, timeout=60)
    except Exception as e:  # noqa: BLE001
        return text_result(f"screenshot failed: {e}", is_error=True)
    data = res.get("data") or {}
    img = data.get("image", "")
    if not res.get("ok") or not img:
        return text_result(json.dumps(res, ensure_ascii=False), is_error=True)
    size = SCREEN_SIZE
    if size is None and data.get("srcWidth") and data.get("srcHeight"):
        size = f"{data['srcWidth']}x{data['srcHeight']}"
    return {
        "content": [
            {"type": "image", "data": img, "mimeType": "image/jpeg"},
            {"type": "text", "text": f"screenshot at scale {scale} (screen is {size}; displayed px x {1/scale} = screen px)"},
        ],
        "isError": False,
    }


def tool_snapshot(args):
    body = {"action": "snapshot"}
    if ADAPTIVE and ADAPTIVE.mode == "on":
        body["batchProperties"] = True
    if args.get("window"):
        body["window"] = args["window"]
    # Narrowed search and skip-if-unchanged polling (Windows desktop-agent).
    for key, field in (("query", "query"), ("role", "role"), ("limit", "limit"), ("if_hash", "ifHash")):
        if args.get(key) not in (None, ""):
            body[field] = args[key]
    if args.get("skip_if_unchanged"):
        body["skipIfUnchanged"] = True
    try:
        res = api(body, timeout=60)
    except Exception as e:  # noqa: BLE001
        return text_result(f"snapshot failed: {e}", is_error=True)
    s = json.dumps(res, ensure_ascii=False)
    if len(s) > 100000:
        s = s[:100000] + "\n...[truncated]"
    return text_result(s, is_error=not res.get("ok", False))


def tool_focus(args):
    return api_text({"action": "focus", "window": args["window"], "strict": True})


def step_call(steps, with_shot=True):
    body = {"action": "step", "steps": steps, "inline": True, "scale": 0.5}
    if ADAPTIVE and with_shot:
        return ADAPTIVE.visual(body)
    try:
        res = api(body, timeout=120)
    except Exception as e:  # noqa: BLE001
        return text_result(f"step failed: {e}", is_error=True)
    content = [{"type": "text", "text": json.dumps({k: v for k, v in res.items() if k != "data"}, ensure_ascii=False)}]
    img = ((res.get("data") or {}).get("shot") or {}).get("image", "")
    if with_shot and img:
        content.append({"type": "image", "data": img, "mimeType": "image/jpeg"})
    return {"content": content, "isError": not res.get("ok", False)}


def tool_click(args):
    step = {"do": "click", "x": args["x"], "y": args["y"]}
    return step_call([step])


def tool_double_click(args):
    return step_call([{"do": "click", "x": args["x"], "y": args["y"]},
                      {"do": "click", "x": args["x"], "y": args["y"], "delay": 120}])


def tool_right_click(args):
    # The agent has no "right_click" step: a click step takes "button".
    return step_call([{"do": "click", "x": args["x"], "y": args["y"], "button": "right"}])


def tool_key(args):
    return step_call([{"do": "key", "chord": args["chord"]}])


def tool_scroll(args):
    return step_call([{"do": "scroll", "x": args["x"], "y": args["y"], "delta": args["delta"]}])


def tool_drag(args):
    # The agent's drag takes x1/y1/x2/y2.
    return step_call([{"do": "drag", "x1": args["x1"], "y1": args["y1"],
                       "x2": args["x2"], "y2": args["y2"]}])


def tool_move(args):
    step = {"do": "move", "x": args["x"], "y": args["y"]}
    if args.get("relative"):
        step["relative"] = True
    return step_call([step])


def tool_paste(args):
    body = {"action": "paste", "text": args["text"], "verify": "strict"}
    return api_text(body, timeout=60)


def _launch_local(args):
    target = args["target"]
    if target.startswith(("http://", "https://")) or "://" in target:
        if IS_WINDOWS:
            os.startfile(target)  # noqa: S606 - user-local tool by design
        else:
            subprocess.Popen(["open" if sys.platform == "darwin" else "xdg-open", target],
                             start_new_session=True)
        return text_result(f"opened: {target}")
    if IS_WINDOWS:
        proc = subprocess.Popen([target] + list(args.get("args", [])),
                                cwd=args.get("cwd") or None,
                                creationflags=0x00000008)  # DETACHED_PROCESS
    else:
        proc = subprocess.Popen([target] + list(args.get("args", [])),
                                cwd=args.get("cwd") or None,
                                start_new_session=True)
    return text_result(f"launched: {target} (pid {proc.pid})")


def _launch_server(args):
    # The agent's launch action: app = path, bundle id / app name (macOS) or URI; args = one string.
    body = {"action": "launch", "app": args["target"]}
    if args.get("args"):
        body["args"] = shlex.join(list(args["args"]))
    if args.get("cwd"):
        log("launch: cwd is ignored in server mode")
    return api_text(body, timeout=60)


def tool_launch(args):
    try:
        if LAUNCH_MODE == "server":
            return _launch_server(args)
        return _launch_local(args)
    except Exception as e:  # noqa: BLE001
        return text_result(f"launch failed: {e}", is_error=True)


def tool_step(args):
    return step_call(args["steps"])


def tool_request(args):
    return api_text(args["body"])


if IS_WINDOWS or SCREEN_SIZE:
    _SHOT_DESC = f"Take a screenshot of the PC screen (JPEG). Coordinates in later tools are full screen pixels ({SCREEN_SIZE}); the image is scaled, so multiply displayed coordinates by 1/scale."
else:
    _SHOT_DESC = "Take a screenshot of the screen (JPEG). Coordinates in later tools are full screen pixels (the size is in the reply); the image is scaled, so multiply displayed coordinates by 1/scale."
if IS_WINDOWS:
    _SNAP_DESC = ("UI Automation snapshot of a window (default: foreground). Returns elements with ids, types, names and rectangles. "
                  "To find something, pass query (words that must all occur in name/automation id/value) and/or role (control type, "
                  "e.g. Button or Button,MenuItem): only the matches come back (limit, default 20), with ids that click accepts. "
                  "To poll a window cheaply, pass skip_if_unchanged=true: an answer identical to your last one becomes {unchanged:true, hash}.")
    _KEY_DESC = "Send a key chord, e.g. 'enter', 'esc', 'ctrl+v', 'alt+tab', 'f5'."
    _LAUNCH_DESC = "Launch a program or open a URI (e.g. steam://rungameid/541210) on the PC."
else:
    _SNAP_DESC = "Accessibility (AX) snapshot of a window (default: foreground). Returns elements with ids, types, names and rectangles."
    _KEY_DESC = "Send a key chord, e.g. 'enter', 'esc', 'cmd+v', 'cmd+tab', 'f5'. On macOS ctrl is the Control key; use cmd for Command shortcuts."
    _LAUNCH_DESC = "Launch an app (path, .app, bundle id or app name) or open a URI on the machine running the agent."

TOOLS = [
    {
        "name": "status",
        "description": "Agent Hands Kit (desktop-agent) status: server version, elevation, session, lock state.",
        "inputSchema": {"type": "object", "properties": {}},
        "handler": tool_status,
    },
    {
        "name": "screenshot",
        "description": _SHOT_DESC,
        "inputSchema": {"type": "object", "properties": {"scale": {"type": "number", "default": 0.5}}},
        "handler": tool_screenshot,
    },
    {
        "name": "snapshot",
        "description": _SNAP_DESC,
        "inputSchema": {"type": "object", "properties": {
            "window": {"type": "string"},
            "query": {"type": "string", "description": "only elements whose name/automationId/value contain every word (case-insensitive)"},
            "role": {"type": "string", "description": "only these control types, comma-separated, e.g. Button,MenuItem"},
            "limit": {"type": "integer", "description": "most matches returned with query/role, 1..300, default 20"},
            "skip_if_unchanged": {"type": "boolean", "description": "answer {unchanged:true, hash} when identical to your last snapshot of this window with the same arguments"},
            "if_hash": {"type": "string", "description": "hash from an earlier answer; unchanged if the new answer has the same hash"},
        }},
        "handler": tool_snapshot,
    },
    {
        "name": "windows",
        "description": "List open windows (hwnd, title, process, bounds, foreground).",
        "inputSchema": {"type": "object", "properties": {}},
        "handler": tool_windows,
    },
    {
        "name": "focus",
        "description": "Bring a window to the foreground by title substring or hwnd string.",
        "inputSchema": {"type": "object", "properties": {"window": {"type": "string"}}, "required": ["window"]},
        "handler": tool_focus,
    },
    {
        "name": "click",
        "description": "Left-click at full-resolution screen coordinates. Returns a screenshot after the click.",
        "inputSchema": {"type": "object", "properties": {"x": {"type": "integer"}, "y": {"type": "integer"}}, "required": ["x", "y"]},
        "handler": tool_click,
    },
    {
        "name": "double_click",
        "description": "Double left-click at full-resolution screen coordinates.",
        "inputSchema": {"type": "object", "properties": {"x": {"type": "integer"}, "y": {"type": "integer"}}, "required": ["x", "y"]},
        "handler": tool_double_click,
    },
    {
        "name": "right_click",
        "description": "Right-click at full-resolution screen coordinates.",
        "inputSchema": {"type": "object", "properties": {"x": {"type": "integer"}, "y": {"type": "integer"}}, "required": ["x", "y"]},
        "handler": tool_right_click,
    },
    {
        "name": "key",
        "description": _KEY_DESC,
        "inputSchema": {"type": "object", "properties": {"chord": {"type": "string"}}, "required": ["chord"]},
        "handler": tool_key,
    },
    {
        "name": "paste",
        "description": "Paste text into the focused control via the clipboard (verified readback). The reliable way to enter text.",
        "inputSchema": {"type": "object", "properties": {"text": {"type": "string"}}, "required": ["text"]},
        "handler": tool_paste,
    },
    {
        "name": "scroll",
        "description": "Mouse wheel at (x, y); delta negative scrolls down in most apps.",
        "inputSchema": {"type": "object", "properties": {"x": {"type": "integer"}, "y": {"type": "integer"}, "delta": {"type": "integer"}}, "required": ["x", "y", "delta"]},
        "handler": tool_scroll,
    },
    {
        "name": "drag",
        "description": "Drag from (x1, y1) to (x2, y2).",
        "inputSchema": {"type": "object", "properties": {"x1": {"type": "integer"}, "y1": {"type": "integer"}, "x2": {"type": "integer"}, "y2": {"type": "integer"}}, "required": ["x1", "y1", "x2", "y2"]},
        "handler": tool_drag,
    },
    {
        "name": "move",
        "description": "Move the mouse to (x, y); with relative=true, move by that offset.",
        "inputSchema": {"type": "object", "properties": {"x": {"type": "integer"}, "y": {"type": "integer"}, "relative": {"type": "boolean"}}, "required": ["x", "y"]},
        "handler": tool_move,
    },
    {
        "name": "launch",
        "description": _LAUNCH_DESC,
        "inputSchema": {"type": "object", "properties": {"target": {"type": "string"}, "args": {"type": "array", "items": {"type": "string"}}, "cwd": {"type": "string"}}, "required": ["target"]},
        "handler": tool_launch,
    },
    {
        "name": "step",
        "description": "Run a sequence of AHK steps in one call and return a screenshot. Step forms: {\"do\":\"click\",\"x\":..,\"y\":..}, {\"do\":\"key\",\"chord\":\"ctrl+l\"}, {\"do\":\"move\",\"x\":..,\"y\":..,\"relative\":true}, {\"do\":\"scroll\",\"x\":..,\"y\":..,\"delta\":-600}, {\"do\":\"paste\",\"text\":\"...\"}. A step's \"delay\" (ms) is the wait BEFORE that step; to hold a key, put the delay on the following keyup step. There is no standalone wait step.",
        "inputSchema": {"type": "object", "properties": {"steps": {"type": "array", "items": {"type": "object"}}}, "required": ["steps"]},
        "handler": tool_step,
    },
    {
        "name": "request",
        "description": "Raw passthrough to the desktop-agent API: pass the full JSON body, e.g. {\"action\":\"status\"}.",
        "inputSchema": {"type": "object", "properties": {"body": {"type": "object"}}, "required": ["body"]},
        "handler": tool_request,
    },
]

if ADAPTIVE:
    def tool_vision(args):
        try:
            if __package__:
                from .ahk_vision import vision
            else:
                from ahk_vision import vision
        except ImportError:
            return text_result("Install numpy and Pillow in the MCP interpreter; see ADAPTIVE.md", True)
        return vision(ADAPTIVE, args)

    _BOX = {"type": "array", "items": {"type": "integer"}, "minItems": 4, "maxItems": 4}
    TOOLS.append({
        "name": "vision",
        "description": ("Start here with guide. Windows read-only scan: one screen rect [x,y,w,h], "
                        "1-4 relative target boxes or local ONNX classId. Parallel, no input. "
                        "read: fixed ROI symbol. teach: label a read ticket. profile: state counts. drop: delete profile. "
                        "shadow: calibrated color detector for 5s. status: GPU counters. report: local metrics."),
        "inputSchema": {"type": "object", "additionalProperties": False, "properties": {
            "op": {"type": "string", "enum": ["guide", "scan", "shadow", "status", "report", "read", "teach", "profile", "drop"]},
            "hwnd": {"type": "integer"}, "rect": _BOX,
            "targets": {"type": "array", "maxItems": 4, "items": _BOX},
            "classId": {"type": "integer", "minimum": 0},
            "frames": {"type": "integer", "minimum": 1, "maximum": 60},
            "hz": {"type": "integer", "minimum": 1, "maximum": 30},
            "workers": {"type": "integer", "enum": [1, 2]},
            "autoPace": {"type": "boolean"},
            "profile": {"type": "string", "pattern": "^[a-zA-Z0-9_-]{1,32}$"},
            "label": {"type": "string", "pattern": "^([a-zA-Z0-9_-]{1,16}|[?])$"},
            "ticket": {"type": "string"},
            "preview": {"type": "boolean"},
            "detector": {"type": "string"}}}, "handler": tool_vision,
    })
    for tool in TOOLS:
        if tool["name"] == "screenshot":
            tool["inputSchema"]["properties"]["full"] = {"type": "boolean"}
            tool["description"] = ("JPEG or unchanged. full=true resets the view at requested scale. "
                                   "For ALL images use screen = origin + displayed pixel * pixelScale per axis.")
    TOOLS.append({
        "name": "adaptive",
        "description": ("Guarded Windows navigation only. run learns 1-8 key/chord, click/x/y or scroll/x/y/delta "
                        "steps with precond and expect (window, uiaText or pixel). Guard pointer with pixel at x,y. "
                        "Re-use skill or chain via replay with same hwnd and skill ID. inspect by skill before replay if unsure. list or forget session skills. "
                        "short uses Before|ctrl+f|After. route chooses one equivalent guarded option. "
                        "library lists templates, bind previews with fresh values. purge deletes a template or all. "
                        "Never send, save, delete or submit. Never retry on uncertainty."),
        "inputSchema": {"type": "object", "required": ["op"], "additionalProperties": False,
                        "properties": {"op": {"enum": ["run", "short", "route", "replay", "inspect", "list", "forget", "library", "bind", "purge"], "type": "string"},
                                       "hwnd": {"type": "integer"}, "skill": {"type": "string"},
                                       "code": {"type": "string", "maxLength": 4096},
                                       "options": {"type": "array", "minItems": 2, "maxItems": 4,
                                                   "items": {"anyOf": [{"type": "string"}, {"type": "object"}]}},
                                       "template": {"type": "string"},
                                       "values": {"type": "array", "items": {"type": "string"}},
                                       "steps": {"type": "array", "minItems": 1, "maxItems": 8,
                                                 "items": {"type": "object"}}}},
        "handler": ADAPTIVE.tool,
    })

CATALOG = {t["name"]: t for t in TOOLS}
COMPACT = ADAPTIVE is not None and (_env("AHK_MCP_COMPACT") or
    ("1" if os.path.isfile(os.path.join(os.path.dirname(__file__), "compact.enabled")) else "0")) == "1"


def describe(args):
    name = args.get("name")
    if not name:
        return text_result(json.dumps(list(CATALOG)))
    if name not in CATALOG:
        return text_result("unknown tool", True)
    return text_result(json.dumps({k: v for k, v in CATALOG[name].items() if k != "handler"},
                                  ensure_ascii=False, separators=(",", ":")))


def dispatch(args):
    name = args.get("name")
    params = args.get("args", {})
    if name not in CATALOG or not isinstance(params, dict):
        return text_result("Use describe for names and schemas", True)
    return CATALOG[name]["handler"](params)


if COMPACT:
    # Keep the two most useful schemas directly invocable. Resolve everything
    # else by name without advertising their full descriptions every turn.
    TOOLS = [
        {"name": "describe", "description": "List tools or fetch one schema by name.",
         "inputSchema": {"type": "object", "properties": {"name": {"type": "string"}}},
         "handler": describe},
        {"name": "call", "description": "Invoke a tool by name, e.g. windows. May send input. Check describe first.",
         "inputSchema": {"type": "object", "required": ["name"],
                         "properties": {"name": {"type": "string"}, "args": {"type": "object"}}},
         "handler": dispatch},
    ]
    for name, desc in (("vision", "Start with op=guide. Read or teach fixed states, scan or report."),
                       ("adaptive", "Guarded navigation only. No sends, saves, deletes or blind retries. See describe.")):
        tool = CATALOG[name]
        props = tool["inputSchema"]["properties"]
        schema = {"type": "object", "properties": {k: {"type": v["type"]} for k, v in props.items()}}
        for key, val in props.items():
            if "items" in val:
                schema["properties"][key]["items"] = val["items"]
        schema["properties"]["op"] = props["op"]
        if name == "adaptive":
            schema["required"] = ["op"]
        TOOLS.append(dict(tool, description=desc, inputSchema=schema))

HANDLERS = {t["name"]: t["handler"] for t in TOOLS}


def handle(msg):
    method = msg.get("method", "")
    mid = msg.get("id")
    if method == "initialize":
        params = msg.get("params") or {}
        version = params.get("protocolVersion") or "2024-11-05"
        return {"jsonrpc": "2.0", "id": mid, "result": {
            "protocolVersion": version,
            "capabilities": {"tools": {}},
            **({"instructions": "Call vision with op=guide once for adaptive navigation, vision and metrics."}
               if ADAPTIVE else {}),
            "serverInfo": {"name": "agent-hands-kit", "version": "1.0.0"},
        }}
    if method == "ping":
        return {"jsonrpc": "2.0", "id": mid, "result": {}}
    if method == "resources/list":
        # No resources are exposed; answer so directory introspection
        # (which probes resources/list and prompts/list) succeeds.
        return {"jsonrpc": "2.0", "id": mid, "result": {"resources": []}}
    if method == "prompts/list":
        return {"jsonrpc": "2.0", "id": mid, "result": {"prompts": []}}
    if method == "tools/list":
        tools = [{"name": t["name"], "description": t["description"],
                  "inputSchema": t["inputSchema"]} for t in TOOLS]
        if ADAPTIVE:
            def catalog_metrics(m):
                m.update(toolCount=len(tools), schemaBytes=len(json.dumps(tools, ensure_ascii=False,
                                                                          separators=(",", ":")).encode()))
                return text_result("")
            ADAPTIVE.measure("tools/list", catalog_metrics)
        return {"jsonrpc": "2.0", "id": mid, "result": {"tools": tools}}
    if method == "tools/call":
        params = msg.get("params") or {}
        name = params.get("name", "")
        args = params.get("arguments") or {}
        actual = args.get("name") if name == "call" and isinstance(args, dict) else name
        if ADAPTIVE and actual != "adaptive":
            ADAPTIVE.tail = None
        handler = HANDLERS.get(name)
        if handler is None:
            return {"jsonrpc": "2.0", "id": mid, "result":
                    text_result(f"unknown tool: {name}", is_error=True)}
        try:
            if ADAPTIVE and actual == "snapshot":
                def snapshot(m):
                    m.update(http=1, batchRequested=ADAPTIVE.mode == "on")
                    return handler(args)
                result = ADAPTIVE.measure("snapshot", snapshot)
            else:
                result = handler(args)
        except Exception as e:  # noqa: BLE001
            log(f"tool {name} error: {e}")
            result = text_result(f"tool error: {e}", is_error=True)
        return {"jsonrpc": "2.0", "id": mid, "result": result}
    if mid is not None:
        return {"jsonrpc": "2.0", "id": mid,
                "error": {"code": -32601, "message": f"method not found: {method}"}}
    return None


def main():
    log("ahk-mcp starting")
    out = sys.stdout.buffer
    for raw in sys.stdin.buffer:
        line = raw.strip()
        if not line:
            continue
        try:
            msg = json.loads(line.decode("utf-8"))
        except Exception as e:  # noqa: BLE001
            log(f"bad json: {e}")
            continue
        try:
            resp = handle(msg)
        except Exception as e:  # noqa: BLE001
            log(f"handle error: {e}")
            resp = None
        if resp is not None:
            out.write((json.dumps(resp, ensure_ascii=False) + "\n").encode("utf-8"))
            out.flush()
    log("ahk-mcp exiting")


if __name__ == "__main__":
    main()
