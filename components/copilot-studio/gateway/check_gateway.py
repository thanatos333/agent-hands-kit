# check_gateway.py - verify a PC Bridge gateway the way Copilot Studio sees it
#
#   python check_gateway.py [URL ...] [--expect N] [--names] [--key-file PATH] [--call TOOL JSON]
#
# For each URL (default http://127.0.0.1:8765/mcp):
#   1. GET <base>/health                        -> 200 {"ok": true}
#   2. POST /mcp WITHOUT Authorization          -> must be 401 (the gate is on)
#   3. POST /mcp with a WRONG Bearer key        -> must be 401 (exact match)
#   4. MCP tools/list with "Authorization: Bearer <key>"  -> tool count (and names with --names)
# The last line is CHECK_OK ... or CHECK_FAILED <reason>, like the other kit tools.
# The key is read from api-key.txt beside this file (or --key-file / PCB_API_KEY) and is never printed.
from __future__ import annotations

import argparse
import asyncio
import json
import os
import sys
import urllib.error
import urllib.request
from pathlib import Path

from fastmcp import Client
from fastmcp.client.transports import StreamableHttpTransport

BASE = Path(__file__).resolve().parent


def _status(url: str, headers: dict | None = None, data: bytes | None = None) -> int:
    req = urllib.request.Request(url, data=data, headers=headers or {}, method="POST" if data is not None else "GET")
    try:
        with urllib.request.urlopen(req, timeout=15) as r:
            return r.status
    except urllib.error.HTTPError as e:
        return e.code


async def _list(url: str, key: str):
    t = StreamableHttpTransport(url, headers={"Authorization": "Bearer " + key})
    async with Client(t, timeout=60) as c:
        return await c.list_tools()


async def _call(url: str, key: str, tool: str, args: dict):
    t = StreamableHttpTransport(url, headers={"Authorization": "Bearer " + key})
    async with Client(t, timeout=120) as c:
        r = await c.call_tool(tool, args, raise_on_error=False)
        return [x.text if x.type == "text" else f"[{x.type}]" for x in r.content]


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("urls", nargs="*", default=["http://127.0.0.1:8765/mcp"])
    ap.add_argument("--expect", type=int, default=0, help="expected number of tools")
    ap.add_argument("--names", action="store_true", help="print tool names")
    ap.add_argument("--descriptions", action="store_true", help="print tool descriptions")
    ap.add_argument("--key-file", default=str(BASE / "api-key.txt"))
    ap.add_argument("--call", nargs=2, metavar=("TOOL", "JSON"), help="also call one tool")
    a = ap.parse_args()
    key = os.environ.get("PCB_API_KEY") or Path(a.key_file).read_text(encoding="utf-8-sig").strip()
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/list"}).encode()
    hdr = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
    fails = []
    for url in a.urls:
        base = url.rsplit("/mcp", 1)[0]
        h = _status(base + "/health")
        noauth = _status(url, hdr, body)
        wrong = _status(url, {**hdr, "Authorization": "Bearer " + "x" * 32}, body)
        bare = _status(url, {**hdr, "Authorization": key}, body)  # key without "Bearer " must fail too
        print(f"{url}\n  health={h} no-auth={noauth} wrong-key={wrong} key-without-Bearer={bare}")
        if h != 200:
            fails.append(f"{url} health {h}")
        if noauth != 401 or wrong != 401 or bare != 401:
            fails.append(f"{url} auth gate not enforced")
        try:
            tools = asyncio.run(_list(url, key))
        except Exception as e:  # noqa: BLE001
            fails.append(f"{url} tools/list {type(e).__name__}: {e}")
            continue
        names = [t.name for t in tools]
        print(f"  tools={len(names)}")
        if a.names:
            print("  " + ", ".join(names))
        if a.descriptions:
            for t in tools:
                print(f"  - {t.name}: {(t.description or '').strip()}")
        if a.expect and len(names) != a.expect:
            fails.append(f"{url} tools={len(names)} expected={a.expect}")
        if a.call:
            out = asyncio.run(_call(url, key, a.call[0], json.loads(a.call[1])))
            print("  call " + a.call[0] + " -> " + " | ".join(out)[:1500])
    if fails:
        print("CHECK_FAILED " + "; ".join(fails))
        return 1
    print(f"CHECK_OK urls={len(a.urls)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
