#!/usr/bin/env python3
"""Keep-alive framing probe (regression test for the first switchover's
Funnel failure): over ONE persistent HTTP connection, send
  1. POST /mcp with a body and NO auth        -> expect 401
  2. POST /mcp with a body and WRONG auth     -> expect 401 (was 400)
  3. POST /mcp initialize with the right key  -> expect 200
An early-return path that leaves the request body unread corrupts the next
request's framing on a reused connection.
Run: keepalive_probe.py <host> <port> <key_file>"""
import http.client
import json
import sys

host, port = sys.argv[1], int(sys.argv[2])
key = open(sys.argv[3], encoding="utf-8-sig").read().strip()
conn = http.client.HTTPConnection(host, port, timeout=30)
body = json.dumps({"jsonrpc": "2.0", "id": 0, "method": "tools/list"})


def post(headers):
    conn.request("POST", "/mcp", body=body, headers=headers)
    resp = conn.getresponse()
    resp.read()
    return resp.status


s1 = post({"Content-Type": "application/json"})
s2 = post({"Content-Type": "application/json",
           "Authorization": "Bearer wrong-key-on-purpose"})
s3 = post({"Content-Type": "application/json",
           "Authorization": "Bearer " + key})
print(f"no-auth={s1} bad-auth={s2} good-init={s3}")
if (s1, s2, s3) == (401, 401, 200):
    print("KEEPALIVE PROBE OK")
    sys.exit(0)
print("KEEPALIVE PROBE FAILED")
sys.exit(1)
