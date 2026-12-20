#!/usr/bin/env python3
"""Production verification for PC Bridge v2 via the Funnel URL.
Read-only / harmless calls only (input-path verification runs separately
against the local endpoint with the Notepad fixture).
Run: prod_verify.py <base_url> <key_file>"""
import json
import sys
import urllib.request

BASE = sys.argv[1].rstrip("/")
KEY = open(sys.argv[2], encoding="utf-8-sig").read().strip()
_id = [0]
PASS, FAIL = [], []


def check(name, cond, detail=""):
    (PASS if cond else FAIL).append(name)
    print(("PASS " if cond else "FAIL ") + name + (f"  [{detail}]" if detail and not cond else ""))


def call(name, args=None):
    _id[0] += 1
    body = {"jsonrpc": "2.0", "id": _id[0], "method": "tools/call",
            "params": {"name": name, "arguments": args or {}}}
    req = urllib.request.Request(BASE + "/mcp", data=json.dumps(body).encode(), method="POST")
    req.add_header("Content-Type", "application/json")
    req.add_header("Authorization", "Bearer " + KEY)
    with urllib.request.urlopen(req, timeout=120) as resp:
        msg = json.loads(resp.read().decode("utf-8"))
    result = msg.get("result") or {}
    text = "\n".join(c.get("text", "") for c in result.get("content", []) if c.get("type") == "text")
    return bool(result.get("isError")), text


def call_json(name, args=None):
    err, text = call(name, args)
    try:
        return err, json.loads(text)
    except Exception:  # noqa: BLE001
        return err, {"raw": text}


_id[0] += 1
req = urllib.request.Request(BASE + "/mcp", data=json.dumps(
    {"jsonrpc": "2.0", "id": _id[0], "method": "initialize",
     "params": {"protocolVersion": "2025-03-26", "capabilities": {},
                "clientInfo": {"name": "prod-verify", "version": "1.0"}}}).encode(), method="POST")
req.add_header("Content-Type", "application/json")
req.add_header("Authorization", "Bearer " + KEY)
with urllib.request.urlopen(req, timeout=60) as resp:
    init = json.loads(resp.read().decode("utf-8"))
check("initialize server name", (init.get("result", {}).get("serverInfo", {}).get("name") == "PC Bridge"),
      json.dumps(init)[:200])

err, res = call_json("win_control_status")
check("win_control_status run", not err and res.get("state") == "run", json.dumps(res)[:200])
err, res = call_json("win_status")
check("win_status pc+agent", not err and "exit=0" in str(res.get("pc", "")) and "agent" in res,
      json.dumps(res)[:250])
err, text = call("win_powershell", {"command": "Get-Date -Format 'yyyy-MM-dd HH:mm:ss'", "timeout_seconds": 30})
check("win_powershell", not err and "exit=0" in text, text[:150])
err, res = call_json("win_observe", {})
check("win_observe refs", not err and "win:o" in res.get("text", ""), json.dumps(res)[:200])
err, res = call_json("win_links", {})
check("win_links answers", not err, json.dumps(res)[:200])
err, res = call_json("win_ref_put", {"value": "https://example.com/bridge-v2-verify"})
check("win_ref_put", not err, json.dumps(res)[:200])
err, res = call_json("win_result", {"op": "win:op-999999"})
check("win_result unknown op", not err and res.get("verdict") == "unknown", json.dumps(res)[:200])
err, text = call("win_old_name_should_fail", {})
check("unknown tool refused", err and "UNKNOWN_TOOL" in text, text[:150])
err, text = call("observe", {})
check("legacy name refused", err and "UNKNOWN_TOOL" in text, text[:150])

print(f"\n{len(PASS)} passed, {len(FAIL)} failed")
sys.exit(1 if FAIL else 0)
