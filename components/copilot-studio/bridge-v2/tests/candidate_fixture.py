#!/usr/bin/env python3
"""Candidate fixture test for PC Bridge v2 (port 18766).

Exercises the real input path through the candidate gateway and its own
desktop-mcp instance against a throwaway Notepad window, plus the management
and precision frames and the SolidCraft proxy (read-only calls only).
Run: python candidate_fixture.py <base_url> <key_file>
Exit 0 = all steps passed.
"""
import json
import sys
import time
import urllib.request
import urllib.error

BASE = sys.argv[1].rstrip("/")
KEY = open(sys.argv[2], encoding="utf-8-sig").read().strip()
_id = [0]
PASS, FAIL = [], []


def check(name, cond, detail=""):
    (PASS if cond else FAIL).append(name)
    print(("PASS " if cond else "FAIL ") + name + (f"  [{detail}]" if detail and not cond else ""))


def rpc(method, params=None):
    _id[0] += 1
    body = {"jsonrpc": "2.0", "id": _id[0], "method": method, "params": params or {}}
    req = urllib.request.Request(BASE + "/mcp", data=json.dumps(body).encode(), method="POST")
    req.add_header("Content-Type", "application/json")
    req.add_header("Authorization", "Bearer " + KEY)
    with urllib.request.urlopen(req, timeout=120) as resp:
        return json.loads(resp.read().decode("utf-8"))


def call(name, args=None):
    msg = rpc("tools/call", {"name": name, "arguments": args or {}})
    result = msg.get("result") or {}
    texts = [c.get("text", "") for c in result.get("content", []) if c.get("type") == "text"]
    images = [c for c in result.get("content", []) if c.get("type") == "image"]
    return bool(result.get("isError")), "\n".join(texts), images


def call_json(name, args=None):
    err, text, _ = call(name, args)
    try:
        return err, json.loads(text)
    except Exception:  # noqa: BLE001
        return err, {"raw": text}


rpc("initialize", {"protocolVersion": "2025-03-26", "capabilities": {},
                   "clientInfo": {"name": "candidate-fixture", "version": "1.0"}})

# ------------------------------------------------------------- frames: mgmt
err, text, _ = call("win_powershell", {"command": "whoami", "timeout_seconds": 30})
check("win_powershell whoami", not err and "exit=0" in text, text[:200])
err, text, _ = call("win_list_dir", {"path": r"C:\Users\Atsuya\tools\copilot-bridge-v2"})
check("win_list_dir v2 dir", not err and "gateway_v2.py" in text, text[:200])
err, text, _ = call("win_read_file", {"path": r"C:\Users\Atsuya\tools\copilot-bridge-v2\control.candidate.json"})
check("win_read_file", not err and "run" in text, text[:200])

# ------------------------------------------------------------- sc proxy (read-only)
err, text, _ = call("sc_pending", {})
check("sc_pending via proxy", not err, text[:300])

# ------------------------------------------------------------- GUI fixture
err, res = call_json("win_open_app", {"name": "notepad", "after": "receipt"})
check("win_open_app notepad", not err, json.dumps(res)[:200])
time.sleep(1.5)
err, res = call_json("win_observe", {})
check("win_observe notepad", not err and "win:o" in res.get("text", ""), json.dumps(res)[:200])
err, res = call_json("win_type", {"text": "bridge v2 fixture 2026-12-21", "after": "delta"})
check("win_type after=delta", not err and res.get("op", "").startswith("win:op-"), json.dumps(res)[:300])
err, res = call_json("win_verify", {"checks": [
    {"kind": "count", "type": "Document", "count": {"min": 1}, "id": "fx"}]})
check("win_verify verdict pass", not err and res.get("verdict") == "pass", json.dumps(res)[:300])
err, text, images = call("win_capture", {})
check("win_capture returns image", not err and len(images) >= 1, f"images={len(images)} text={text[:120]}")
err, text, images = call("win_capture_area", {"process": "notepad"})
check("win_capture_area image block", len(images) >= 1, f"images={len(images)} text={text[:120]}")
# close notepad, discarding the fixture text
err, res = call_json("win_focus", {"window": "notepad", "after": "receipt"})
err2, res2 = call_json("win_key", {"keys": "alt+F4", "after": "receipt"})
time.sleep(1.0)
err, res = call_json("win_observe", {})
text = res.get("text", "") if isinstance(res, dict) else ""
# a save-confirmation dialog, if present, offers a discard button; click it by ref
import re
m = re.search(r'"(?:Don\'t Save|保存しない)"[^\n]*<(win:o\d+:i\d+)>', text)
if m:
    call_json("win_click", {"target": m.group(1), "after": "receipt"})
    time.sleep(0.7)
# whether or not a dialog appeared, make sure no fixture notepad survives
call("win_powershell", {"command": "Get-Process notepad -ErrorAction SilentlyContinue | Stop-Process -Force", "timeout_seconds": 30})
err, text, _ = call("win_powershell", {"command": "if (Get-Process notepad -ErrorAction SilentlyContinue) { 'STILL' } else { 'GONE' }", "timeout_seconds": 30})
check("notepad fixture cleaned up", "GONE" in text, text[:200])
print(f"\n{len(PASS)} passed, {len(FAIL)} failed")
sys.exit(1 if FAIL else 0)
