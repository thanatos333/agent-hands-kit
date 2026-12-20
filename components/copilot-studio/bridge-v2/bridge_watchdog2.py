# bridge_watchdog2.py - restart PC Bridge v2 when real tool calls stop working.
#
# Same policy as bridge_watchdog.py (gate 7): /health alone cannot see a
# wedged bridge (2026-12-17: health OK, every tool call hung), so each check
# makes real MCP tool calls. v2 differences:
#   * probes use the v2 names: win_control_status (always allowed) and
#     win_status (exercises the PowerShell path that hung in 2026-12).
#   * probes are plain urllib JSON-RPC (no FastMCP client): the v2 gateway is
#     a stateless stdlib server.
#   * the restart command defaults to bridge_restart_v2.ps1 next to this file.
# After --threshold consecutive failed checks the restart command runs.
# Safety: cooldown between restarts, a daily restart cap, and a pause file
# (watchdog.pause next to the state file) that skips checks entirely.
#
# Run once per scheduler tick:  pythonw bridge_watchdog2.py --once
from __future__ import annotations

import argparse
import json
import subprocess
import sys
import tempfile
import time
import urllib.request
import urllib.error
from dataclasses import dataclass
from pathlib import Path

HERE = Path(__file__).parent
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


def _parse(raw: bytes):
    text = raw.decode("utf-8", "replace")
    msgs = []
    for line in text.splitlines():
        line = line.strip()
        if line.startswith("data:"):
            payload = line[5:].strip()
            if payload:
                try:
                    msgs.append(json.loads(payload))
                except Exception:  # noqa: BLE001
                    pass
    if msgs:
        return msgs
    try:
        return [json.loads(text)]
    except Exception:  # noqa: BLE001
        return [{"unparsed": text[:500]}]


class Probe:
    def __init__(self, url: str, key: str, timeout: float):
        self.url = url
        self.key = key
        self.timeout = timeout
        self._id = 0

    def _req(self, body):
        data = json.dumps(body).encode()
        req = urllib.request.Request(self.url, data=data, method="POST")
        req.add_header("Content-Type", "application/json")
        req.add_header("Accept", "application/json, text/event-stream")
        req.add_header("Authorization", "Bearer " + self.key)
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as resp:
                return resp.status, _parse(resp.read())
        except urllib.error.HTTPError as e:
            return e.code, _parse(e.read())

    def call(self, name, args=None):
        self._id += 1
        st, msgs = self._req({"jsonrpc": "2.0", "id": self._id, "method": "tools/call",
                              "params": {"name": name, "arguments": args or {}}})
        for m in msgs:
            if isinstance(m, dict) and "result" in m:
                r = m["result"]
                text = "\n".join(c.get("text", "") for c in r.get("content", [])
                                 if c.get("type") == "text")
                return bool(r.get("isError")), text
        raise RuntimeError(f"{name}: no result (http {st})")

    def run(self) -> str:
        self._req({"jsonrpc": "2.0", "id": 0, "method": "initialize",
                   "params": {"protocolVersion": "2025-03-26", "capabilities": {},
                              "clientInfo": {"name": "bridge-watchdog2", "version": "2.0"}}})
        is_err, txt = self.call("win_control_status")
        if is_err:
            raise RuntimeError("win_control_status error: " + txt[:200])
        try:
            state = json.loads(txt).get("state")
        except Exception:  # noqa: BLE001
            state = None
        if state not in ("run", "stop"):
            raise RuntimeError("win_control_status unexpected: " + txt[:200])
        is_err, txt = self.call("win_status")
        if is_err:
            if STOP_MARK in txt:
                return "ok (user stop flag set; call path answered)"
            raise RuntimeError("win_status error: " + txt[:200])
        if "exit=0" not in txt:
            raise RuntimeError("win_status unexpected: " + txt[:200])
        return "ok " + txt[:120].replace("\n", " | ")


def probe(url: str, key: str, timeout: float) -> tuple[bool, str]:
    t0 = time.monotonic()
    try:
        detail = Probe(url, key, timeout).run()
        return True, f"{detail} ({time.monotonic() - t0:.2f}s)"
    except Exception as e:  # noqa: BLE001
        return False, f"{type(e).__name__}: {str(e)[:300]} ({time.monotonic() - t0:.1f}s)"


# ---------------------------------------------------------------- main
def log(path: Path, msg: str) -> None:
    line = f"{time.strftime('%Y-%m-%d %H:%M:%S')} {msg}"
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        with path.open("a", encoding="utf-8") as f:
            f.write(line + "\n")
        if path.stat().st_size > 2_000_000:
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
    """Run the restart command with a hard deadline; output to a temp file."""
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
    ap.add_argument("--key-file", default=str(HERE / "api-key.txt"))
    ap.add_argument("--state", default=str(HERE / "watchdog-state.json"))
    ap.add_argument("--log", default=str(HERE / "watchdog.log"))
    ap.add_argument("--probe-timeout", type=float, default=45.0)
    ap.add_argument("--threshold", type=int, default=2)
    ap.add_argument("--cooldown", type=float, default=900.0)
    ap.add_argument("--max-per-day", type=int, default=6)
    ap.add_argument("--restart-cmd", default=None,
                    help="command line (JSON list) run on restart; default: powershell -File bridge_restart_v2.ps1")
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
            "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(HERE / "bridge_restart_v2.ps1")]
        if a.dry_run:
            log(log_p, f"RESTART decided (dry-run, not executed): {cmd}")
            state["last_restart_result"] = "dry-run"
        else:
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
