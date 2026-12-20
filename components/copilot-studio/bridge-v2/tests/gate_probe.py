#!/usr/bin/env python3
"""Gate probe: with control state = stop, everything except the control
status tool must be refused (core GUI tools AND the frames), and the control
status tool must still answer. Run: gate_probe.py <base_url> <key_file>"""
import json
import sys
import urllib.request

BASE = sys.argv[1].rstrip("/")
KEY = open(sys.argv[2], encoding="utf-8-sig").read().strip()
_id = [100]


def call(name, args=None):
    _id[0] += 1
    body = {"jsonrpc": "2.0", "id": _id[0], "method": "tools/call",
            "params": {"name": name, "arguments": args or {}}}
    req = urllib.request.Request(BASE + "/mcp", data=json.dumps(body).encode(), method="POST")
    req.add_header("Content-Type", "application/json")
    req.add_header("Authorization", "Bearer " + KEY)
    with urllib.request.urlopen(req, timeout=60) as resp:
        msg = json.loads(resp.read().decode("utf-8"))
    result = msg.get("result") or {}
    text = "\n".join(c.get("text", "") for c in result.get("content", []) if c.get("type") == "text")
    return bool(result.get("isError")), text


fails = []
err, text = call("win_control_status")
try:
    state = json.loads(text).get("state")
except Exception:  # noqa: BLE001
    state = None
if err or state != "stop":
    fails.append(f"win_control_status while stopped: err={err} text={text[:150]}")
for name, args in [("win_observe", {}), ("win_powershell", {"command": "whoami"}),
                   ("win_click_at", {"x": 1, "y": 1}), ("sc_pending", {})]:
    err, text = call(name, args)
    if not err or "CONTROL" not in text and "stop" not in text.lower():
        fails.append(f"{name} not refused while stopped: err={err} text={text[:150]}")
if fails:
    print("GATE PROBE FAILED")
    for f in fails:
        print(" -", f)
    sys.exit(1)
print("GATE PROBE OK: all non-exempt tools refused while stopped; control status answered")
