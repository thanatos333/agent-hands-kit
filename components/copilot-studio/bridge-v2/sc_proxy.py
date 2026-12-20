#!/usr/bin/env python3
"""sc_proxy.py - SolidCraft MCP proxy for PC Bridge v2.

The v1 gateway proxied the SolidCraft CLI's MCP server (stdio) under the sc_
namespace. Names are kept as sc_* in v2: SolidCraft exists only on this PC,
so the namespace cannot collide with the Mac bridge, and the SolidCraft skill
guide refers to these names.

The downstream starts lazily (first tools/list or sc_ call). If it cannot
start, tools/list falls back to the static definitions captured from the live
v1 bridge (frame_schemas.SC_SCHEMAS) and calls return an error until the
downstream is up; the gateway itself never dies because SolidCraft is down.
"""
import json
import subprocess
import threading

from frame_schemas import SC_SCHEMAS

SC_EXE = r"C:\Program Files\SolidCraft\solidcraft-cli.exe"
SC_ARGS = ["mcp", "--headless", "--allow-path", r"D:\strata-work"]


class ScProxy:
    def __init__(self, exe=SC_EXE, args=None):
        self.exe = exe
        self.args = args or SC_ARGS
        self.proc = None
        self._id = 0
        self._lock = threading.Lock()
        self._tools = None  # live tools/list cache
        self.start_error = None

    # ------------------------------------------------------------ lifecycle
    def _start(self):
        if self.proc is not None and self.proc.poll() is None:
            return True
        try:
            self.proc = subprocess.Popen(
                [self.exe] + self.args, stdin=subprocess.PIPE,
                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                text=True, encoding="utf-8", bufsize=1)
            self._rpc("initialize", {"protocolVersion": "2025-03-26",
                                     "capabilities": {},
                                     "clientInfo": {"name": "pc-bridge-v2",
                                                    "version": "2.0"}})
            self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})
            self.start_error = None
            return True
        except Exception as e:  # noqa: BLE001
            self.start_error = str(e)
            self.proc = None
            return False

    def _send(self, msg):
        self.proc.stdin.write(json.dumps(msg) + "\n")
        self.proc.stdin.flush()

    def _rpc(self, method, params):
        self._id += 1
        mid = self._id
        self._send({"jsonrpc": "2.0", "id": mid, "method": method, "params": params})
        while True:
            line = self.proc.stdout.readline()
            if not line:
                raise RuntimeError("solidcraft-cli closed the pipe")
            try:
                msg = json.loads(line)
            except Exception:  # noqa: BLE001
                continue
            if msg.get("id") == mid:
                return msg

    # ------------------------------------------------------------ interface
    def tool_defs(self):
        """Live tools/list when available, static v1 definitions otherwise.

        The downstream exposes unprefixed names (batch, measure, ...); the v1
        gateway's proxy namespace added the sc_ prefix, so do the same here.
        """
        with self._lock:
            if self._tools is None and self._start():
                try:
                    msg = self._rpc("tools/list", {})
                    tools = (msg.get("result") or {}).get("tools") or []
                    if tools:
                        self._tools = [
                            {**t, "name": t["name"] if t["name"].startswith("sc_")
                             else "sc_" + t["name"]} for t in tools]
                except Exception as e:  # noqa: BLE001
                    self.start_error = str(e)
            if self._tools is not None:
                return self._tools
        return [{"name": n, "description": d["description"],
                 "inputSchema": d["inputSchema"]} for n, d in SC_SCHEMAS.items()]

    def names(self):
        return [t["name"] for t in self.tool_defs()]

    def call(self, name, args):
        """Returns (content_blocks, is_error)."""
        with self._lock:
            if not self._start():
                return ([{"type": "text",
                          "text": f"ERROR: SolidCraft downstream unavailable: {self.start_error}"}], True)
            try:
                downstream = name[3:] if name.startswith("sc_") else name
                msg = self._rpc("tools/call", {"name": downstream, "arguments": args or {}})
            except Exception as e:  # noqa: BLE001
                self.proc = None
                return ([{"type": "text", "text": f"ERROR: SolidCraft call failed: {e}"}], True)
            result = msg.get("result")
            if result is None:
                err = (msg.get("error") or {}).get("message", "unknown error")
                return ([{"type": "text", "text": f"ERROR: {err}"}], True)
            return (result.get("content", []), bool(result.get("isError")))
