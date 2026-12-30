"""Checks for ahk_mcp.py (no network: `api` is replaced by a recorder).

On Windows with no AHK_* env: every tool sends exactly what the original
wrapper (ahk_mcp.orig.py, if present next to this file) sent, except the two
approved fixes (right_click, drag). tools/list must be identical.
Elsewhere (macOS/Linux): checks the env switches and server-mode launch.
Run: python test_ahk_mcp.py
"""
import importlib.util
import json
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
FAILS = []


def check(cond, what):
    print(("ok   " if cond else "FAIL ") + what)
    if not cond:
        FAILS.append(what)


def load(path, name):
    spec = importlib.util.spec_from_file_location(name, path)
    m = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(m)
    return m


def instrument(m):
    calls = []

    def fake_api(body, timeout=120):
        calls.append(("api", json.loads(json.dumps(body))))
        return {"ok": True, "data": {"image": "QUJD", "srcWidth": 2880, "srcHeight": 1800, "shot": {"image": "QUJD"}}}

    class FakeProc:
        pid = 4242

    def fake_popen(argv, **kw):
        calls.append(("popen", list(argv), sorted(kw)))
        return FakeProc()

    def patch():  # subprocess/os are shared between loaded copies: re-point them before each call
        m.api = fake_api
        m.subprocess.Popen = fake_popen
        if hasattr(m.os, "startfile"):
            m.os.startfile = lambda t: calls.append(("startfile", t))
    m._test_patch = patch
    patch()
    return calls


CASES = [
    ("status", {}), ("windows", {}), ("screenshot", {"scale": 0.25}), ("snapshot", {"window": "Note"}),
    ("focus", {"window": "Note"}), ("click", {"x": 10, "y": 20}), ("double_click", {"x": 1, "y": 2}),
    ("right_click", {"x": 5, "y": 6}), ("key", {"chord": "ctrl+l"}), ("paste", {"text": "あ"}),
    ("scroll", {"x": 1, "y": 2, "delta": -600}), ("drag", {"x1": 1, "y1": 2, "x2": 3, "y2": 4}),
    ("move", {"x": 3, "y": 4, "relative": True}), ("launch", {"target": "https://example.com"}),
    ("launch", {"target": "notepad.exe", "args": ["a b", "c"]}),
    ("step", {"steps": [{"do": "key", "chord": "enter"}]}), ("request", {"body": {"action": "ping"}}),
]


def run(m, calls, name, args):
    del calls[:]
    m._test_patch()
    r = m.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": args}})
    return list(calls), r["result"]


def windows_checks():
    for k in [k for k in os.environ if k.startswith("AHK_") or k.startswith("DESKTOP_AGENT_")]:
        del os.environ[k]
    new = load(os.path.join(HERE, "ahk_mcp.py"), "ahk_new")
    check(new.API_URL == "http://127.0.0.1:8791/", "windows default API_URL unchanged")
    check(new.TOKEN_PATH == os.path.expandvars(r"%USERPROFILE%\tools\desktop-agent\token.txt"), "windows default TOKEN_PATH unchanged")
    check(new.LAUNCH_MODE == "local", "windows default launch is local")
    orig_path = os.path.join(HERE, "ahk_mcp.orig.py")
    if not os.path.exists(orig_path):
        print("skip original comparison (ahk_mcp.orig.py not present)")
        return
    orig = load(orig_path, "ahk_orig")
    lo = orig.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/list"})
    ln = new.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/list"})
    check(lo == ln, "tools/list identical to the original")
    co, cn = instrument(orig), instrument(new)
    for name, args in CASES:
        a, ra = run(orig, co, name, args)
        b, rb = run(new, cn, name, args)
        if name == "right_click":
            check(b == [("api", {"action": "step", "steps": [{"do": "click", "x": 5, "y": 6, "button": "right"}], "inline": True, "scale": 0.5})],
                  "right_click now sends a click step with button=right (Q4)")
        elif name == "drag":
            check(b == [("api", {"action": "step", "steps": [{"do": "drag", "x1": 1, "y1": 2, "x2": 3, "y2": 4}], "inline": True, "scale": 0.5})],
                  "drag now sends x1/y1/x2/y2 (Q4)")
        else:
            check(a == b and ra == rb, f"{name} {json.dumps(args, ensure_ascii=False)}: same request and result as the original")


def other_checks():
    for k in [k for k in os.environ if k.startswith("AHK_") or k.startswith("DESKTOP_AGENT_")]:
        del os.environ[k]
    m = load(os.path.join(HERE, "ahk_mcp.py"), "ahk_mac_default")
    check(m.API_URL == "http://127.0.0.1:8791/", "default API_URL")
    check(m.TOKEN_PATH == os.path.expanduser("~/tools/desktop-agent/token.txt"), "non-Windows default token path ~/tools/desktop-agent/token.txt")
    check(m.LAUNCH_MODE == "server", "non-Windows default launch is server")
    calls = instrument(m)
    c, r = run(m, calls, "launch", {"target": "com.apple.TextEdit", "args": ["a b", "c"]})
    check(c == [("api", {"action": "launch", "app": "com.apple.TextEdit", "args": "'a b' c"})], "server launch body (args quoted into one string)")
    c, r = run(m, calls, "screenshot", {"scale": 0.5})
    check("screen is 2880x1800" in r["content"][1]["text"], "screenshot note uses the size the agent reports")
    tl = m.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/list"})["result"]["tools"]
    d = {t["name"]: t["description"] for t in tl}
    check("2560x1440" not in d["screenshot"] and "cmd+v" in d["key"] and "AX" in d["snapshot"], "macOS-flavoured descriptions")
    c, r = run(m, calls, "snapshot", {"window": "Note", "query": "save as", "role": "Button", "limit": 5, "skip_if_unchanged": True})
    check(c == [("api", {"action": "snapshot", "window": "Note", "query": "save as", "role": "Button", "limit": 5, "skipIfUnchanged": True})],
          "snapshot passes query/role/limit/skip_if_unchanged through")
    c, r = run(m, calls, "snapshot", {"if_hash": "ab12", "query": ""})
    check(c == [("api", {"action": "snapshot", "ifHash": "ab12"})], "snapshot if_hash passed, empty query dropped")
    c, r = run(m, calls, "snapshot", {"window": "Note"})
    check(c == [("api", {"action": "snapshot", "window": "Note"})], "plain snapshot body unchanged")

    os.environ.update({"DESKTOP_AGENT_PORT": "9001", "DESKTOP_AGENT_DIR": "/tmp/da"})
    m = load(os.path.join(HERE, "ahk_mcp.py"), "ahk_mac_env1")
    check(m.API_URL == "http://127.0.0.1:9001/" and m.TOKEN_PATH == "/tmp/da/token.txt", "DESKTOP_AGENT_PORT / DESKTOP_AGENT_DIR honoured")
    os.environ.update({"AHK_API_URL": "http://127.0.0.1:9100", "AHK_TOKEN_PATH": "~/t.txt", "AHK_LAUNCH": "local", "AHK_SCREEN_SIZE": "3024x1964"})
    m = load(os.path.join(HERE, "ahk_mcp.py"), "ahk_mac_env2")
    check(m.API_URL == "http://127.0.0.1:9100/" and m.TOKEN_PATH == os.path.expanduser("~/t.txt"), "AHK_API_URL / AHK_TOKEN_PATH override")
    calls = instrument(m)
    c, r = run(m, calls, "launch", {"target": "/usr/bin/true", "args": ["x"]})
    check(c and c[0][0] == "popen" and c[0][1] == ["/usr/bin/true", "x"] and "start_new_session" in c[0][2], "AHK_LAUNCH=local starts the program detached")
    c, r = run(m, calls, "screenshot", {"scale": 0.5})
    check("screen is 3024x1964" in r["content"][1]["text"], "AHK_SCREEN_SIZE used in the note")
    c, r = run(m, calls, "right_click", {"x": 5, "y": 6})
    check(c[0][1]["steps"] == [{"do": "click", "x": 5, "y": 6, "button": "right"}], "right_click fixed on macOS too")


if __name__ == "__main__":
    print(f"python {sys.version.split()[0]} os.name={os.name}")
    if os.name == "nt":
        windows_checks()
    else:
        other_checks()
    print(f"{len(FAILS)} failure(s)")
    sys.exit(1 if FAILS else 0)
