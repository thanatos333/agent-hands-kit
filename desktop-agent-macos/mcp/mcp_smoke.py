"""End-to-end check of ahk_mcp.py against a running desktop-agent (used in CI on macOS).

Starts the wrapper as an MCP stdio server, calls tools and checks that the agent
accepts each request (ok:true). Run: python3 mcp_smoke.py [path/to/ahk_mcp.py]
"""
import json
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
wrapper = sys.argv[1] if len(sys.argv) > 1 else os.path.join(HERE, "ahk_mcp.py")
p = subprocess.Popen([sys.executable, wrapper], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
n = 0
fails = []


def rpc(method, params=None):
    global n
    n += 1
    p.stdin.write((json.dumps({"jsonrpc": "2.0", "id": n, "method": method, "params": params or {}}) + "\n").encode())
    p.stdin.flush()
    return json.loads(p.stdout.readline())


def call(name, args, expect_ok=True):
    r = rpc("tools/call", {"name": name, "arguments": args})["result"]
    texts = [c["text"] for c in r["content"] if c["type"] == "text"]
    images = [c for c in r["content"] if c["type"] == "image"]
    ok = expect_ok is None or (not r["isError"]) == expect_ok
    print(("ok   " if ok else "FAIL ") + f"{name} {json.dumps(args)} -> isError={r['isError']} images={len(images)} {texts[0][:300] if texts else ''}")
    if not ok:
        fails.append(name)
    return r


init = rpc("initialize", {"protocolVersion": "2024-11-05"})
print("initialize:", init["result"]["serverInfo"])
tools = [t["name"] for t in rpc("tools/list")["result"]["tools"]]
print("tools:", tools)
call("status", {})
call("windows", {})
call("screenshot", {"scale": 0.25})
call("snapshot", {}, expect_ok=None)  # headless runner: may have no foreground window
call("click", {"x": 400, "y": 300})
call("right_click", {"x": 400, "y": 300})
call("key", {"chord": "esc"})
call("drag", {"x1": 300, "y1": 300, "x2": 360, "y2": 340})
call("move", {"x": 5, "y": 5, "relative": True})
call("scroll", {"x": 400, "y": 300, "delta": -120})
call("double_click", {"x": 400, "y": 300})
call("step", {"steps": [{"do": "key", "chord": "esc"}, {"do": "move", "x": 500, "y": 400, "delay": 50}]})
call("launch", {"target": "com.apple.TextEdit"})
call("request", {"body": {"action": "ping"}})
call("request", {"body": {"action": "no-such-action"}}, expect_ok=False)
p.stdin.close()
p.wait(timeout=10)
print(f"{len(fails)} failure(s)")
sys.exit(1 if fails else 0)
