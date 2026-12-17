# smoke_gateway.py - start the gate 7 gateway.py candidate on a test port and make
# real calls through it. Uses the live bridge folder read-only (GW_BASE: api key,
# control.json, desktop-mcp config, game_tools.py); never binds 8765, never touches
# the AronaCopilotBridge task. Its own process tree is killed at the end.
#   python tests/smoke_gateway.py [port]
import asyncio
import os
import subprocess
import sys
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import bridge_hardening as bh  # noqa: E402
import bridge_watchdog as wd  # noqa: E402

LIVE = Path(r"C:\Users\Atsuya\tools\copilot-bridge")
PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 8787
assert PORT != 8765
KEY = (LIVE / "api-key.txt").read_text(encoding="utf-8").strip()
URL = f"http://127.0.0.1:{PORT}/mcp"


async def acall(tool, args=None, timeout=90):
    from fastmcp import Client
    from fastmcp.client.transports import StreamableHttpTransport

    t = StreamableHttpTransport(URL, headers={"Authorization": "Bearer " + KEY})
    async with Client(t, timeout=timeout) as c:
        r = await c.call_tool(tool, args or {}, raise_on_error=False)
        return r.is_error, wd._text(r)


def call(tool, args=None):
    t0 = time.monotonic()
    e, txt = asyncio.run(acall(tool, args))
    return e, txt, time.monotonic() - t0


def main() -> int:
    env = dict(os.environ, GW_PORT=str(PORT), GW_BASE=str(LIVE))
    err = open(Path(os.environ.get("TEMP", ".")) / f"gate7-smoke-{PORT}.err.log", "wb")
    p = subprocess.Popen([sys.executable, str(ROOT / "gateway.py")], cwd=str(ROOT), env=env,
                         stdout=subprocess.DEVNULL, stderr=err, creationflags=bh.subprocess.CREATE_NO_WINDOW)
    fails = 0
    try:
        for _ in range(60):
            if wd.health(f"http://127.0.0.1:{PORT}/health", 1).startswith("200"):
                break
            time.sleep(0.5)
        print("health:", wd.health(f"http://127.0.0.1:{PORT}/health", 2))

        def check(name, ok, info):
            nonlocal fails
            fails += 0 if ok else 1
            print(f"{'PASS' if ok else 'FAIL'} {name}: {info}")

        e, t, dt = call("control_status")
        check("control_status", not e, f"{dt:.2f}s {t[:60]!r}")
        e, t, dt = call("pc_status")
        check("pc_status", (not e) and t.startswith("exit=0"), f"{dt:.2f}s {t.splitlines()[1:3]}")
        e, t, dt = call("run_powershell", {"command": "Write-Output gate7-smoke", "timeout_seconds": 20})
        check("run_powershell quick", t.strip() == "exit=0\ngate7-smoke", f"{dt:.2f}s")
        # stuck command (grandchild holds the pipe) while other calls go on
        res = {}
        th = threading.Thread(target=lambda: res.setdefault("r", call(
            "run_powershell", {"command": "ping -n 45 -w 1003 127.0.0.1", "timeout_seconds": 5})))
        th.start()
        time.sleep(1)
        others = [call("pc_status")[2] for _ in range(2)] + [call("control_status")[2]]
        th.join(30)
        e, t, dt = res.get("r", (True, "no result", 99))
        check("run_powershell stuck grandchild", t == "error: command timed out" and dt < 12, f"{dt:.1f}s {t!r}")
        check("other calls meanwhile", max(others) < 5, ", ".join(f"{x:.2f}s" for x in others))
        r = subprocess.run(["powershell", "-NoProfile", "-Command",
                            "@(Get-CimInstance Win32_Process -Filter \"Name='PING.EXE'\" | "
                            "? { $_.CommandLine -match '-w 1003' }).Count"], capture_output=True)
        check("ping tree killed", r.stdout.decode().strip() == "0", r.stdout.decode().strip())
        e, t, dt = call("not_a_tool")
        check("unknown tool still errors normally", e, f"{t[:80]!r}")
    finally:
        bh.kill_tree(p.pid)
        err.close()
    print("smoke fails:", fails)
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
