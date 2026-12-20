#!/usr/bin/env python3
"""ps_runner.py - bounded PowerShell execution + per-call budgets for Bridge v2.

Derived from bridge_hardening.py (Gate 7, components/copilot-studio/bridge-gate7)
with the FastMCP middleware parts removed: Bridge v2 is a plain stdlib server,
so the timeout policy is applied by the server (worker thread + join deadline)
using call_budget() from here, and run_ps_blocking() is used directly.

run_ps_blocking cannot hang after its timeout: output goes to temporary files
(not pipes a grandchild could keep open), the whole process tree is killed with
taskkill /T, and every step after the timeout is itself bounded.
"""
from __future__ import annotations

import os
import subprocess
import tempfile

PS_MIN, PS_MAX = 5, 600  # run_powershell timeout clamp (same as gate 7)
OUTPUT_CAP = 1_000_000  # bytes read back from each of stdout / stderr

DEFAULT_CALL_TIMEOUT = float(os.environ.get("GW_CALL_TIMEOUT", "120"))  # s, any tool
LONG_CALL_TIMEOUT = float(os.environ.get("GW_LONG_CALL_TIMEOUT", "600"))  # s, sc_* (CAD batches)
GRACE_SECONDS = float(os.environ.get("GW_TIMEOUT_GRACE", "15"))  # s added to a tool's own timeout
MAX_CALL_TIMEOUT = float(os.environ.get("GW_MAX_CALL_TIMEOUT", "660"))  # s, hard cap


def _num(v):
    try:
        return float(v)
    except (TypeError, ValueError):
        return None


def call_budget(name, args=None):
    """Seconds a tool call may run before the gateway stops waiting for it."""
    args = args or {}
    budget = DEFAULT_CALL_TIMEOUT
    if name.startswith("sc_"):
        budget = max(budget, LONG_CALL_TIMEOUT)
    ts = _num(args.get("timeout_seconds"))
    if ts is not None:
        if name in ("win_powershell", "run_powershell"):
            ts = max(PS_MIN, min(ts, PS_MAX))
        budget = max(budget, ts + GRACE_SECONDS)
    tms = _num(args.get("timeout_ms"))
    if tms is not None:
        budget = max(budget, tms / 1000.0 + GRACE_SECONDS)
    ms = _num(args.get("ms"))  # key_hold / mouse_button hold time
    if ms is not None:
        budget = max(budget, ms / 1000.0 + GRACE_SECONDS)
    return min(budget, MAX_CALL_TIMEOUT)


def decode(b: bytes) -> str:
    try:
        return b.decode("utf-8")
    except UnicodeDecodeError:
        return b.decode("cp932", errors="replace")


def kill_tree(pid: int) -> bool:
    """taskkill /T /F; True when taskkill reports success. No pipes, bounded."""
    try:
        r = subprocess.run(["taskkill", "/T", "/F", "/PID", str(pid)], stdin=subprocess.DEVNULL,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=15,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        return r.returncode == 0
    except Exception:  # noqa: BLE001
        return False


def _stop(p: subprocess.Popen) -> None:
    if not kill_tree(p.pid):
        try:
            p.kill()
        except Exception:  # noqa: BLE001
            pass
    try:
        p.wait(timeout=5)
    except Exception:  # noqa: BLE001
        pass


def run_ps_blocking(command: str, timeout_seconds: int = 60) -> str:
    """Same contract and output as the v1 gateway's run_powershell."""
    t = max(PS_MIN, min(int(timeout_seconds), PS_MAX))
    with tempfile.TemporaryFile() as fo, tempfile.TemporaryFile() as fe:
        try:
            p = subprocess.Popen(
                ["powershell", "-NoProfile", "-NonInteractive", "-Command", command],
                stdin=subprocess.DEVNULL, stdout=fo, stderr=fe,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
        except Exception as e:  # noqa: BLE001
            return f"error: {e}"
        try:
            p.wait(timeout=t)
        except subprocess.TimeoutExpired:
            _stop(p)
            return "error: command timed out"
        except BaseException as e:  # noqa: BLE001
            _stop(p)
            return f"error: {e}"
        fo.seek(0)
        fe.seek(0)
        out, err = fo.read(OUTPUT_CAP), fe.read(OUTPUT_CAP)
    return (f"exit={p.returncode}\n" + decode(out or b"") + decode(err or b""))[:9000]
