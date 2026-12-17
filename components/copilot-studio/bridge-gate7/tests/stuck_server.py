# stuck_server.py - stand-in PC Bridge for gate 7 tests (never the real bridge).
#
# Same transport, auth and /health as gateway.py, on a test port. The tools the
# watchdog calls (control_status, pc_status) behave according to a mode file read
# on every call, so a test can switch the server between healthy and stuck:
#   ok        normal answers
#   hang      pc_status never returns (await forever) while /health stays 200
#   hang_all  control_status hangs too
#   error     pc_status raises
# --hardened adds bridge_hardening.CallTimeout, GET /stats (as the gate 7 gateway) plus test tools:
#   quick, hang_sync (blocks a worker thread), hang_async, run_powershell (shared runner)
import argparse
import asyncio
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from fastmcp import FastMCP  # noqa: E402
from fastmcp.exceptions import ToolError  # noqa: E402

ap = argparse.ArgumentParser()
ap.add_argument("--port", type=int, required=True)
ap.add_argument("--key", required=True)
ap.add_argument("--mode-file", required=True)
ap.add_argument("--hardened", action="store_true")
a = ap.parse_args()
MODE = Path(a.mode_file)


def mode() -> str:
    try:
        return MODE.read_text(encoding="utf-8").strip() or "ok"
    except Exception:  # noqa: BLE001
        return "ok"


server = FastMCP("stuck-test")


@server.tool()
async def control_status() -> str:
    if mode() == "hang_all":
        await asyncio.Event().wait()
    return '{"state":"run"}'


@server.tool()
async def pc_status() -> str:
    m = mode()
    if m in ("hang", "hang_all"):
        await asyncio.Event().wait()
    if m == "error":
        raise ToolError("simulated failure")
    if m == "stop":
        raise ToolError("[CONTROL STATUS: stop] PC operations have been stopped by the user.")
    return "exit=0\ntestuser\ntesthost\n" + time.strftime("%Y-%m-%d %H:%M:%S")


if a.hardened:
    from bridge_hardening import CallTimeout, run_ps, stats_json  # noqa: E402

    server.add_middleware(CallTimeout())

    @server.tool()
    def quick() -> str:
        return "quick-ok"

    @server.tool()
    def hang_sync(seconds: float = 60) -> str:
        time.sleep(seconds)
        return "hang_sync finished"

    @server.tool()
    async def hang_async() -> str:
        await asyncio.Event().wait()
        return "never"

    @server.tool()
    async def run_powershell(command: str, timeout_seconds: int = 60) -> str:
        return await run_ps(command, timeout_seconds)

    @server.tool()
    def stats() -> str:
        return stats_json()


class Auth:
    def __init__(self, app):
        self.app = app

    async def __call__(self, scope, receive, send):
        if scope["type"] == "http" and scope.get("path") == "/health":
            body = b'{"ok":true}'
            await send({"type": "http.response.start", "status": 200,
                        "headers": [(b"content-type", b"application/json"), (b"content-length", str(len(body)).encode())]})
            await send({"type": "http.response.body", "body": body})
            return
        if scope["type"] == "http":
            h = {k.lower(): v for k, v in scope.get("headers") or []}
            if h.get(b"authorization", b"").decode() != f"Bearer {a.key}":
                body = b'{"error":"unauthorized"}'
                await send({"type": "http.response.start", "status": 401,
                            "headers": [(b"content-type", b"application/json"), (b"content-length", str(len(body)).encode())]})
                await send({"type": "http.response.body", "body": body})
                return
            if a.hardened and scope.get("path") == "/stats":  # as gateway.py: gate 7 only, behind auth
                body = stats_json().encode()
                await send({"type": "http.response.start", "status": 200,
                            "headers": [(b"content-type", b"application/json"), (b"content-length", str(len(body)).encode())]})
                await send({"type": "http.response.body", "body": body})
                return
        await self.app(scope, receive, send)


if __name__ == "__main__":
    import uvicorn

    app = server.http_app(path="/mcp", transport="streamable-http")
    uvicorn.run(Auth(app), host="127.0.0.1", port=a.port, log_level="warning")
