# bridge_hardening.py - keep one stuck tool call from stalling the whole PC Bridge.
#
# Used by gateway.py (gate 7). Two parts:
#   * CallTimeout middleware: every tool call gets a time budget. When the budget
#     runs out the caller gets a ToolError right away and the stuck work is
#     abandoned (left to finish or die in the background) instead of holding the
#     MCP session / HTTP request open until the client sees a 504.
#   * run_ps_blocking(): PowerShell runner that cannot hang after its timeout.
#     subprocess.run(timeout=...) kills only powershell.exe and then calls
#     communicate() with no timeout; a grandchild that inherited the stdout pipe
#     keeps that read blocked for as long as it lives. Here the whole process
#     tree is killed (taskkill /T) and the final read is bounded too.
from __future__ import annotations

import asyncio
import json
import os
import subprocess
import sys
import threading
import time
from pathlib import Path
from typing import Any, Callable

from fastmcp.exceptions import ToolError
from fastmcp.server.middleware import Middleware

# ---------------------------------------------------------------- settings
DEFAULT_CALL_TIMEOUT = float(os.environ.get("GW_CALL_TIMEOUT", "120"))  # s, any tool
LONG_CALL_TIMEOUT = float(os.environ.get("GW_LONG_CALL_TIMEOUT", "600"))  # s, sc_* (CAD batches)
GRACE_SECONDS = float(os.environ.get("GW_TIMEOUT_GRACE", "15"))  # s added to a tool's own timeout
MAX_CALL_TIMEOUT = float(os.environ.get("GW_MAX_CALL_TIMEOUT", "660"))  # s, hard cap
THREAD_TOKENS = int(os.environ.get("GW_THREAD_TOKENS", "100"))  # anyio worker threads (default 40)
PS_MIN, PS_MAX = 5, 600  # run_powershell timeout clamp (unchanged from the old gateway)

STATS: dict[str, Any] = {"calls": 0, "timeouts": 0, "abandoned_running": 0, "last_timeout": None}
_stats_lock = threading.Lock()


def _log(msg: str) -> None:
    print(f"[gate7 {time.strftime('%Y-%m-%d %H:%M:%S')}] {msg}", file=sys.stderr, flush=True)


def _num(v: Any) -> float | None:
    try:
        return float(v)
    except (TypeError, ValueError):
        return None


def call_budget(name: str, args: dict | None) -> float:
    """Seconds a tool call may run before the gateway gives up on it."""
    args = args or {}
    budget = DEFAULT_CALL_TIMEOUT
    if name.startswith("sc_"):
        budget = max(budget, LONG_CALL_TIMEOUT)
    ts = _num(args.get("timeout_seconds"))
    if ts is not None:
        if name == "run_powershell":
            ts = max(PS_MIN, min(ts, PS_MAX))
        budget = max(budget, ts + GRACE_SECONDS)
    tms = _num(args.get("timeout_ms"))
    if tms is not None:
        budget = max(budget, tms / 1000.0 + GRACE_SECONDS)
    ms = _num(args.get("ms"))  # key_hold / mouse_button hold time
    if ms is not None:
        budget = max(budget, ms / 1000.0 + GRACE_SECONDS)
    return min(budget, MAX_CALL_TIMEOUT)


def _swallow(task: asyncio.Task) -> None:
    with _stats_lock:
        STATS["abandoned_running"] = max(0, STATS["abandoned_running"] - 1)
    if not task.cancelled():
        exc = task.exception()
        if exc is not None:
            _log(f"abandoned call finished late with {type(exc).__name__}: {str(exc)[:200]}")


class CallTimeout(Middleware):
    """Per-call time budget. Must be the outermost tool middleware that waits."""

    def __init__(self, budget: Callable[[str, dict | None], float] = call_budget):
        self.budget = budget
        self._tokens_set = False

    def _raise_thread_tokens(self) -> None:
        if self._tokens_set:
            return
        self._tokens_set = True
        try:
            import anyio.to_thread

            lim = anyio.to_thread.current_default_thread_limiter()
            if lim.total_tokens < THREAD_TOKENS:
                lim.total_tokens = THREAD_TOKENS
        except Exception as e:  # noqa: BLE001
            _log(f"thread limiter not raised: {e}")

    async def on_call_tool(self, context, call_next):
        self._raise_thread_tokens()
        name = context.message.name
        args = context.message.arguments or {}
        budget = self.budget(name, args)
        with _stats_lock:
            STATS["calls"] += 1
        # Run the call as its own task and wait for it with asyncio.wait, not
        # asyncio.wait_for: wait_for cancels on timeout and then waits for the
        # cancellation to finish, which never happens for a call stuck in a
        # worker thread (anyio run_sync is not cancellable) or in a hung stdio
        # proxy read. asyncio.wait returns at the deadline no matter what.
        task = asyncio.ensure_future(call_next(context))
        t0 = time.monotonic()
        done, _ = await asyncio.wait({task}, timeout=budget)
        if task in done:
            return task.result()
        task.cancel()
        task.add_done_callback(_swallow)
        with _stats_lock:
            STATS["timeouts"] += 1
            STATS["abandoned_running"] += 1
            STATS["last_timeout"] = {"tool": name, "budget_s": budget, "at": time.strftime("%Y-%m-%d %H:%M:%S")}
        _log(f"TIMEOUT tool={name} budget={budget:.0f}s waited={time.monotonic() - t0:.1f}s "
             f"abandoned_running={STATS['abandoned_running']}")
        raise ToolError(
            f"[gateway timeout] The tool '{name}' did not finish within {budget:.0f} s. "
            "The gateway stopped waiting so that other calls can continue; the operation may "
            "still finish or fail in the background. Check the result before retrying."
        )


# ---------------------------------------------------------------- PowerShell
def decode(b: bytes) -> str:
    try:
        return b.decode("utf-8")
    except UnicodeDecodeError:
        return b.decode("cp932", errors="replace")


def kill_tree(pid: int) -> None:
    try:
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(pid)], capture_output=True, timeout=15,
                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    except Exception:  # noqa: BLE001
        pass


def run_ps_blocking(command: str, timeout_seconds: int = 60) -> str:
    """Same contract and output as the old run_powershell, but bounded in time."""
    t = max(PS_MIN, min(int(timeout_seconds), PS_MAX))
    try:
        p = subprocess.Popen(
            ["powershell", "-NoProfile", "-NonInteractive", "-Command", command],
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
    except Exception as e:  # noqa: BLE001
        return f"error: {e}"
    try:
        out, err = p.communicate(timeout=t)
    except subprocess.TimeoutExpired:
        kill_tree(p.pid)
        try:
            p.communicate(timeout=5)
        except Exception:  # noqa: BLE001  (a survivor still holds the pipe)
            for s in (p.stdout, p.stderr):
                try:
                    s.close()
                except Exception:  # noqa: BLE001
                    pass
        return "error: command timed out"
    except Exception as e:  # noqa: BLE001
        kill_tree(p.pid)
        return f"error: {e}"
    return (f"exit={p.returncode}\n" + decode(out or b"") + decode(err or b""))[:9000]


async def run_ps(command: str, timeout_seconds: int = 60) -> str:
    """run_ps_blocking in a worker thread that is abandoned (not awaited) on cancel."""
    import anyio.to_thread

    return await anyio.to_thread.run_sync(run_ps_blocking, command, timeout_seconds, abandon_on_cancel=True)


def stats_json() -> str:
    with _stats_lock:
        return json.dumps(STATS, ensure_ascii=False)
