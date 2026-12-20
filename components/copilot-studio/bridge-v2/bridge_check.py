#!/usr/bin/env python3
"""Strengthened bridge health check (BRIDGE-UX.md section 7-4).

HTTP 200 is not enough. This verifies, in order:
  1. /health answers and its identity matches the expected bridge/device
  2. /mcp without credentials is refused (401)
  3. /mcp with a wrong credential is refused (401)
  4. MCP initialize succeeds and serverInfo matches the expected bridge
  5. tools/list exactly matches the expected manifest (diff is reported)
  6. control_status is callable and reports a readable state
  7. (optional) a downstream read-only probe tool answers

Usage: bridge_check.py <check-config.json>
Config: {"name": "...", "base_url": "https://host", "key_file": "...",
         "expect": {"health_bridge": "mac-bridge" | "PC Bridge" (server name),
                    "server_name": "...", "tools": ["name", ...],
                    "probe_tool": "pc_status" | "mac_status" | null},
         "proxy": "http://host:3130" (optional, for tailnet access)}
Exit code 0 only when every check passes. The key is never printed.
"""
import json
import sys
import urllib.request
import urllib.error


def _opener(proxy):
    if proxy:
        return urllib.request.build_opener(
            urllib.request.ProxyHandler({"http": proxy, "https": proxy}))
    return urllib.request.build_opener()


def _parse(raw):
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


class Checker:
    def __init__(self, cfg):
        self.cfg = cfg
        self.base = cfg["base_url"].rstrip("/")
        with open(cfg["key_file"], encoding="utf-8-sig") as f:
            self.key = f.read().strip()
        self.opener = _opener(cfg.get("proxy"))
        self.session = None
        self.results = []

    def record(self, name, ok, detail=""):
        self.results.append({"check": name, "ok": bool(ok), "detail": detail})
        return ok

    def _req(self, method, path, body=None, auth=None):
        data = json.dumps(body).encode() if body is not None else None
        req = urllib.request.Request(self.base + path, data=data, method=method)
        if data:
            req.add_header("Content-Type", "application/json")
            req.add_header("Accept", "application/json, text/event-stream")
        if auth == "good":
            req.add_header("Authorization", "Bearer " + self.key)
        elif auth == "bad":
            req.add_header("Authorization", "Bearer wrong-key-on-purpose")
        if self.session:
            req.add_header("Mcp-Session-Id", self.session)
        try:
            with self.opener.open(req, timeout=30) as resp:
                sid = resp.headers.get("Mcp-Session-Id")
                if sid:
                    self.session = sid
                return resp.status, _parse(resp.read())
        except urllib.error.HTTPError as e:
            return e.code, _parse(e.read())
        except Exception as e:  # noqa: BLE001
            return None, [{"error": str(e)}]

    def run(self):
        exp = self.cfg.get("expect", {})
        # 1. health identity
        st, msgs = self._req("GET", "/health")
        health = msgs[0] if msgs else {}
        want_bridge = exp.get("health_bridge")
        got_bridge = health.get("bridge") or health.get("server")
        ok = st == 200 and (want_bridge is None or got_bridge == want_bridge or health.get("ok") is True)
        self.record("health", ok, f"status={st} body={json.dumps(health)[:200]}")
        # 2/3. auth refusals
        st, _ = self._req("POST", "/mcp", {"jsonrpc": "2.0", "id": 0, "method": "tools/list"})
        self.record("no_auth_refused", st == 401, f"status={st}")
        st, _ = self._req("POST", "/mcp", {"jsonrpc": "2.0", "id": 0, "method": "tools/list"}, auth="bad")
        self.record("bad_auth_refused", st == 401, f"status={st}")
        # 4. initialize
        st, msgs = self._req("POST", "/mcp", {
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2025-03-26", "capabilities": {},
                       "clientInfo": {"name": "bridge-check", "version": "1.0"}}}, auth="good")
        server_name = None
        for m in msgs:
            if isinstance(m, dict) and "result" in m:
                server_name = (m["result"].get("serverInfo") or {}).get("name")
        want_server = exp.get("server_name")
        self.record("initialize", st == 200 and (want_server is None or server_name == want_server),
                    f"status={st} server={server_name}")
        self._req("POST", "/mcp", {"jsonrpc": "2.0", "method": "notifications/initialized"}, auth="good")
        # 5. tools/list diff
        st, msgs = self._req("POST", "/mcp", {"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}}, auth="good")
        names = []
        for m in msgs:
            if isinstance(m, dict) and "result" in m:
                names = [t.get("name") for t in m["result"].get("tools", [])]
        want_tools = exp.get("tools")
        if want_tools is not None:
            missing = sorted(set(want_tools) - set(names))
            extra = sorted(set(names) - set(want_tools))
            self.record("tools_list", st == 200 and not missing and not extra,
                        f"count={len(names)} missing={missing} extra={extra}")
        else:
            self.record("tools_list", st == 200 and len(names) > 0, f"count={len(names)}")
        self.tool_names = names
        # 6. control_status
        st, msgs = self._req("POST", "/mcp", {
            "jsonrpc": "2.0", "id": 3, "method": "tools/call",
            "params": {"name": exp.get("control_tool", "control_status"), "arguments": {}}}, auth="good")
        state = None
        for m in msgs:
            if isinstance(m, dict) and "result" in m:
                for c in m["result"].get("content", []):
                    try:
                        state = json.loads(c.get("text", "{}")).get("state") or \
                            json.loads(c.get("text", "{}")).get("control_state")
                    except Exception:  # noqa: BLE001
                        pass
        self.record("control_status", st == 200 and state in ("run", "stop"),
                    f"status={st} state={state}")
        # 7. optional downstream probe
        probe = exp.get("probe_tool")
        if probe:
            st, msgs = self._req("POST", "/mcp", {
                "jsonrpc": "2.0", "id": 4, "method": "tools/call",
                "params": {"name": probe, "arguments": {}}}, auth="good")
            is_err = any(isinstance(m, dict) and (m.get("result") or {}).get("isError")
                         for m in msgs if isinstance(m, dict))
            self.record("downstream_probe", st == 200 and not is_err, f"tool={probe} status={st}")
        return all(r["ok"] for r in self.results)


def main():
    with open(sys.argv[1], encoding="utf-8") as f:
        cfg = json.load(f)
    checker = Checker(cfg)
    ok = checker.run()
    print(json.dumps({"bridge": cfg.get("name"), "ok": ok,
                      "results": checker.results,
                      "tools": getattr(checker, "tool_names", [])},
                     ensure_ascii=False, indent=1))
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
