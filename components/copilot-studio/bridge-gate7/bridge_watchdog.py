# bridge_watchdog.py - restart the PC Bridge when real tool calls stop working.
#
# 2026-12-17: the bridge answered /health while every tool call hung (clients saw 504).
# /health alone cannot see that, so each check makes real MCP tool calls over the
# same path Copilot Studio uses (Streamable HTTP + Bearer key -> FastMCP -> tool):
#   1. control_status  (always allowed, even while the user stop flag is set)
#   2. pc_status       (runs PowerShell in a worker thread: the path that hung)
# A check fails when either call errors or does not finish within --probe-timeout.
# After --threshold consecutive failed checks the restart command runs
# (bridge_restart.ps1: end task AronaCopilotBridge, kill leftovers, run task, health).
# Safety: cooldown between restarts, a daily restart cap, and a pause file
# (watchdog.pause next to the state file) that skips checks entirely.
#
# Run once per scheduler tick:  pythonw bridge_watchdog.py --once
# Test against another port:     --url http://127.0.0.1:8799/mcp --key-file k.txt --dry-run
from __future__ import annotations

import argparse
import asyncio
import json
import subprocess
import sys
import tempfile
import threading
import time
import urllib.request
from dataclasses import dataclass
from pathlib import Path

HERE = Path(__file__).parent
DEFAULT_BRIDGE = Path(r"C:\Users\Atsuya\tools\copilot-bridge")
STOP_MARK = "[CONTROL STATUS: stop]"


# ---------------------------------------------------------------- decision (pure)
@dataclass
class Policy:
    threshold: int = 2  # consecutive failed checks before a restart
    cooldown_s: float = 900.0  # no second restart within 15 min
    max_per_day: int = 6  # restarts per local calendar day


def decide(state: dict, ok: bool, now: float, policy: Policy, day: str) -> tuple[dict, str]:
    """Return (new_state, action). action: ok | fail | restart | cooldown | limit."""
    s = dict(state)
    s.setdefault("failures", 0)
    s.setdefault("last_restart", 0.0)
    if s.get("day") != day:
        s["day"] = day
        s["restarts_today"] = 0
    s.setdefault("restarts_today", 0)
    s["last_check"] = now
    if ok:
        s["failures"] = 0
        s["last_ok"] = now
        return s, "ok"
    s["failures"] += 1
    if s["failures"] < policy.threshold:
        return s, "fail"
    if now - float(s["last_restart"]) < policy.cooldown_s:
        return s, "cooldown"
    if s["restarts_today"] >= policy.max_per_day:
        return s, "limit"
    s["failures"] = 0
    s["last_restart"] = now
    s["restarts_today"] += 1
    return s, "restart"


# ---------------------------------------------------------------- probes
def health(url: str, timeout: float) -> str:
    try:
        with urllib.request.urlopen(url, timeout=timeout) as r:
            return f"{r.status} {r.read(200).decode('utf-8', 'replace')}"
    except Exception as e:  # noqa: BLE001
        return f"FAIL {type(e).__name__}: {e}"


async def _calls(url: str, key: str, timeout: float) -> str:
    from fastmcp import Client
    from fastmcp.client.transports import StreamableHttpTransport

    t = StreamableHttpTransport(url, headers={"Authorization": "Bearer " + key})
    async with Client(t, timeout=timeout) as c:
        r1 = await c.call_tool("control_status", {}, raise_on_error=False)
        if r1.is_error:
            raise RuntimeError("control_status error: " + _text(r1)[:200])
        r2 = await c.call_tool("pc_status", {}, raise_on_error=False)
        txt = _text(r2)
        if r2.is_error:
            if STOP_MARK in txt:
                return "ok (user stop flag set; call path answered)"
            raise RuntimeError("pc_status error: " + txt[:200])
        if not txt.startswith("exit=0"):
            raise RuntimeError("pc_status unexpected: " + txt[:200])
        return "ok " + " | ".join(x.strip() for x in txt.splitlines()[1:4])


def _text(r) -> str:
    return "\n".join(getattr(x, "text", "") for x in (r.content or []))


def probe(url: str, key: str, timeout: float) -> tuple[bool, str]:
    """Real tool calls with a hard overall deadline."""
    t0 = time.monotonic()
    box: dict = {}

    def worker() -> None:
        try:
            box["detail"] = asyncio.run(asyncio.wait_for(_calls(url, key, timeout), timeout + 5))
        except asyncio.TimeoutError:
            box["err"] = "TIMEOUT"
        except BaseException as e:  # noqa: BLE001  (ExceptionGroup from anyio too)
            box["err"] = f"{type(e).__name__}: {str(e)[:300]}"

    # daemon thread + join deadline: even a client that hangs while cancelling
    # cannot keep the watchdog from reaching its decision
    th = threading.Thread(target=worker, daemon=True)
    th.start()
    th.join(timeout + 15)
    dt = time.monotonic() - t0
    if th.is_alive():
        return False, f"HARD TIMEOUT (client did not return) after {dt:.1f}s"
    if "detail" in box:
        return True, f"{box['detail']} ({dt:.2f}s)"
    return False, f"{box.get('err', 'unknown')} ({dt:.1f}s)"


# ---------------------------------------------------------------- main
def log(path: Path, msg: str) -> None:
    line = f"{time.strftime('%Y-%m-%d %H:%M:%S')} {msg}"
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        with path.open("a", encoding="utf-8") as f:
            f.write(line + "\n")
        if path.stat().st_size > 2_000_000:  # keep the log small
            old = path.with_suffix(".log.1")
            old.unlink(missing_ok=True)
            path.rename(old)
    except Exception:  # noqa: BLE001
        pass
    if sys.stdout:
        try:
            print(line, flush=True)
        except Exception:  # noqa: BLE001
            pass


def _kill_tree(p: subprocess.Popen) -> None:
    try:
        r = subprocess.run(["taskkill", "/T", "/F", "/PID", str(p.pid)], stdin=subprocess.DEVNULL,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=15,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        ok = r.returncode == 0
    except Exception:  # noqa: BLE001
        ok = False
    if not ok:
        try:
            p.kill()
        except Exception:  # noqa: BLE001
            pass
    try:
        p.wait(timeout=5)
    except Exception:  # noqa: BLE001
        pass


def run_restart(cmd: list[str], timeout: float) -> str:
    """Run the restart command with a hard deadline. Output goes to a temporary file, not a
    pipe, so a process it starts (the new gateway) cannot hold this call open."""
    with tempfile.TemporaryFile() as f:
        try:
            p = subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=f, stderr=subprocess.STDOUT,
                                 creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        except Exception as e:  # noqa: BLE001
            return f"restart command failed: {e}"
        try:
            p.wait(timeout=timeout)
            timed_out = False
        except subprocess.TimeoutExpired:
            _kill_tree(p)
            timed_out = True
        f.seek(0)
        out = f.read(200_000).decode("utf-8", "replace")
    tail = " / ".join(x.strip() for x in out.strip().splitlines()[-4:])
    if timed_out:
        return f"restart command timed out after {timeout:.0f}s (killed) {tail[:300]}"
    return f"exit={p.returncode} {tail[:400]}"


def save_state(state_p: Path, log_p: Path, state: dict) -> None:
    try:
        state_p.parent.mkdir(parents=True, exist_ok=True)
        tmp = state_p.with_suffix(state_p.suffix + ".tmp")
        tmp.write_text(json.dumps(state, indent=1), encoding="utf-8")
        tmp.replace(state_p)
    except Exception as e:  # noqa: BLE001
        log(log_p, f"state write failed: {e}")


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--url", default="http://127.0.0.1:8765/mcp")
    ap.add_argument("--health-url", default=None)
    ap.add_argument("--key-file", default=str(DEFAULT_BRIDGE / "api-key.txt"))
    ap.add_argument("--state", default=str(DEFAULT_BRIDGE / "watchdog-state.json"))
    ap.add_argument("--log", default=str(DEFAULT_BRIDGE / "watchdog.log"))
    ap.add_argument("--probe-timeout", type=float, default=45.0)
    ap.add_argument("--threshold", type=int, default=2)
    ap.add_argument("--cooldown", type=float, default=900.0)
    ap.add_argument("--max-per-day", type=int, default=6)
    ap.add_argument("--restart-cmd", default=None,
                    help="command line (JSON list) run on restart; default: powershell -File bridge_restart.ps1")
    ap.add_argument("--restart-timeout", type=float, default=120.0)
    ap.add_argument("--dry-run", action="store_true", help="decide and log, but do not run the restart")
    ap.add_argument("--once", action="store_true", help="one check (scheduler mode); default too")
    a = ap.parse_args(argv)

    state_p, log_p = Path(a.state), Path(a.log)
    health_url = a.health_url or a.url.rsplit("/", 1)[0] + "/health"
    if state_p.with_name("watchdog.pause").exists():
        log(log_p, "paused (watchdog.pause present); no check")
        return 0
    try:
        state = json.loads(state_p.read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        state = {}
    key = Path(a.key_file).read_text(encoding="utf-8").strip()

    h = health(health_url, 5)
    ok, detail = probe(a.url, key, a.probe_timeout)
    now = time.time()
    state, action = decide(state, ok, now, Policy(a.threshold, a.cooldown, a.max_per_day),
                           time.strftime("%Y-%m-%d", time.localtime(now)))
    kind = "" if ok else (" [health OK but tool call failed: the 2026-12-17 pattern]" if h.startswith("200") else " [health also failing]")
    log(log_p, f"check {'OK' if ok else 'FAIL'} health={h[:40]!r} call={detail}{kind} "
               f"failures={state['failures']} action={action}")
    if action == "restart":
        cmd = json.loads(a.restart_cmd) if a.restart_cmd else [
            "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(DEFAULT_BRIDGE / "bridge_restart.ps1")]
        if a.dry_run:
            log(log_p, f"RESTART decided (dry-run, not executed): {cmd}")
            state["last_restart_result"] = "dry-run"
        else:
            # Persist the decision first (failures reset, restart counted, cooldown started): if the
            # restart hangs, or this process is ended by the task time limit, the next run still
            # sees it and the cooldown and the daily cap hold.
            state["last_restart_result"] = "started"
            save_state(state_p, log_p, state)
            log(log_p, f"RESTART executing: {cmd}")
            res = run_restart(cmd, a.restart_timeout)
            state["last_restart_result"] = res
            log(log_p, f"RESTART result: {res}")
            time.sleep(5)
            log(log_p, f"after restart health={health(health_url, 5)[:60]!r}")
    elif action in ("cooldown", "limit"):
        log(log_p, f"restart suppressed ({action}); last_restart={state.get('last_restart')} "
                   f"restarts_today={state.get('restarts_today')}")
    save_state(state_p, log_p, state)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
