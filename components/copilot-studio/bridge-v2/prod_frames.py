#!/usr/bin/env python3
"""prod_frames.py - the non-core tool frames of PC Bridge v2.

Bridge v2's core (bridge2_core) covers the desktop-mcp GUI tools with target
refs and three-tier results. Production v1 also exposed three more frames,
kept here as separate frames (BRIDGE-UX.md section 3: shell / file changes /
precision input stay separate tools with their own authority):

- management: win_powershell / win_read_file / win_write_file / win_list_dir
  (v1 semantics copied from gateway.py; PowerShell goes through the bounded
  gate-7 runner in ps_runner.py)
- precision input: the game_tools set, ported in game_tools2.py
  (win_click_at, win_capture_area, win_emergency_stop, ...)

Handlers take the raw arguments dict and return either a string (sent as one
text content block; a leading "REFUSED/ERROR:" or "ERROR:" marks the MCP
result as an error, mirroring bridge2_core._check_done) or a list of MCP
content blocks (win_capture_area returns text + image).
"""
import inspect
import json
from pathlib import Path

import game_tools2
from ps_runner import decode, run_ps_blocking

# external name -> internal operation id (gate judgement uses these)
FRAME_INTERNAL = {
    "win_powershell": "powershell",
    "win_read_file": "read_file",
    "win_write_file": "write_file",
    "win_list_dir": "list_dir",
    "win_click_at": "click_at",
    "win_mouse_move_relative": "mouse_move_relative",
    "win_key_hold": "key_hold",
    "win_key_down_up": "key_down_up",
    "win_mouse_button": "mouse_button",
    "win_mouse_drag": "mouse_drag",
    "win_input_sequence": "input_sequence",
    "win_capture_area": "capture_area",
    "win_find_on_screen": "find_on_screen",
    "win_click_text": "click_text",
    "win_desktop_lease": "desktop_lease",
    "win_cursor_state": "cursor_state",
    "win_window_info": "window_info",
    "win_release_all": "release_all",
    "win_emergency_stop": "emergency_stop",
}
GAME_EXTERNAL = {  # external name -> game_tools2 internal function name
    "win_click_at": "click_at",
    "win_mouse_move_relative": "mouse_move_relative",
    "win_key_hold": "key_hold",
    "win_key_down_up": "key_down_up",
    "win_mouse_button": "mouse_button",
    "win_mouse_drag": "mouse_drag",
    "win_input_sequence": "input_sequence",
    "win_capture_area": "capture",
    "win_find_on_screen": "find_on_screen",
    "win_click_text": "click_text",
    "win_desktop_lease": "desktop_lease",
    "win_cursor_state": "cursor_state",
    "win_window_info": "window_info",
    "win_release_all": "release_all",
    "win_emergency_stop": "emergency_stop",
}


# ---------------------------------------------------------------- management
def _powershell(args):
    return run_ps_blocking(str(args.get("command", "")),
                           int(args.get("timeout_seconds", 60)))


def _read_file(args):
    try:
        data = Path(str(args["path"])).read_bytes()
        return decode(data)[: int(args.get("max_chars", 8000))]
    except Exception as e:  # noqa: BLE001
        return f"error: {e}"


def _write_file(args):
    try:
        p = Path(str(args["path"]))
        p.parent.mkdir(parents=True, exist_ok=True)
        content = str(args.get("content", ""))
        p.write_text(content, encoding="utf-8")
        return f"wrote {len(content)} chars to {args['path']}"
    except Exception as e:  # noqa: BLE001
        return f"error: {e}"


def _list_dir(args):
    try:
        items = []
        for it in sorted(Path(str(args["path"])).iterdir(),
                         key=lambda x: (x.is_file(), x.name.lower())):
            items.append(f"{'[dir] ' if it.is_dir() else ''}{it.name}"
                         + ("" if it.is_dir() else f" ({it.stat().st_size} B)"))
        return "\n".join(items)[:9000] if items else "(empty)"
    except Exception as e:  # noqa: BLE001
        return f"error: {e}"


MGMT_HANDLERS = {
    "win_powershell": _powershell,
    "win_read_file": _read_file,
    "win_write_file": _write_file,
    "win_list_dir": _list_dir,
}


def _call_game(fn, args):
    """Call a game_tools2 function with only the arguments it declares."""
    sig = inspect.signature(fn)
    kwargs = {k: v for k, v in (args or {}).items() if k in sig.parameters}
    return fn(**kwargs)


class Frames:
    """Dispatch table for every non-core, non-SolidCraft production tool."""

    def __init__(self, mcp_cfg_path):
        self.game = game_tools2.build_frames(mcp_cfg_path)
        self.handlers = dict(MGMT_HANDLERS)
        for ext, internal_fn in GAME_EXTERNAL.items():
            fn = self.game[internal_fn]
            self.handlers[ext] = (lambda f: lambda args: _call_game(f, args))(fn)

    def names(self):
        return list(self.handlers)

    def call(self, external, args):
        return self.handlers[external](args or {})


def result_is_error(result):
    """True when a frame result represents a refusal/error (v1 text contract)."""
    if isinstance(result, str):
        return result.startswith("REFUSED") or result.startswith("ERROR") \
            or result.startswith("error:")
    return False


def to_content(result):
    """Normalize a frame result to MCP content blocks."""
    if isinstance(result, list):
        return result
    if isinstance(result, str):
        return [{"type": "text", "text": result}]
    return [{"type": "text", "text": json.dumps(result, ensure_ascii=False)}]
