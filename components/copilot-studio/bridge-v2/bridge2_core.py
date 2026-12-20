#!/usr/bin/env python3
"""Bridge v2 core (device-neutral logic), per BRIDGE-UX.md.

Implements, independent of transport:
- Fixed external->internal name tables (win_ / mac_). Unknown names are
  rejected; the control gate judges by INTERNAL operation id only, never by
  suffix/prefix matching (BRIDGE-UX.md section 3, ControlGate trap).
- Session-scoped persistent target references ("win:o<rev>:i<n>") that survive
  the downstream renumbering of items: identity (type+label) is matched
  uniquely across observations; ambiguous or vanished targets are refused
  BEFORE anything is sent.
- Three-tier action results: after=receipt / delta / verify. Delta is capped
  (8 entries or 1000 chars, then more=true + continuation revision); a scope
  change (front window/document) discards the delta and returns a short fresh
  observation. An empty delta never claims success.
- An operation log so results can be re-queried (win_result / mac_result)
  instead of re-sending input after a timeout.

Downstream access goes through two small interfaces so tests can substitute
fakes: McpDownstream.call_tool(name, args) -> text, and
AgentDownstream.call(body) -> dict (the desktop-agent HTTP API shape).
"""
import json
import re
import threading

# ---------------------------------------------------------------- name tables
# external name -> internal operation id. The gate and all policy decisions use
# the internal id. Adding a prefix to an external name therefore cannot change
# gate behaviour.
WIN_TOOLS = {
    "win_control_status": "control_status",
    "win_status": "status",
    "win_observe": "observe",
    "win_click": "click",
    "win_click_point": "click_point",
    "win_type": "type",
    "win_key": "key",
    "win_scroll": "scroll",
    "win_focus": "focus",
    "win_open_app": "open_app",
    "win_wait_for": "wait_for",
    "win_capture": "capture",
    "win_links": "links",
    "win_verify": "verify",
    "win_ref_put": "ref_put",
    "win_open_ref": "open_ref",
    "win_commit": "commit",
    "win_result": "result",
}
MAC_TOOLS = {
    "mac_control_status": "control_status",
    "mac_status": "status",
    "mac_observe": "observe",
    "mac_screenshot": "screenshot",
    "mac_windows": "windows",
    "mac_click": "click",
    "mac_key": "key",
    "mac_paste": "paste",
    "mac_scroll": "scroll",
    "mac_focus": "focus",
    "mac_launch": "launch",
    "mac_step": "step",
    "mac_request": "request",
}
GATE_EXEMPT = {"control_status"}  # internal ids callable while stopped

DELTA_MAX_ENTRIES = 8
DELTA_MAX_CHARS = 1000


class BridgeError(Exception):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code


# ---------------------------------------------------------------- control gate
class ControlGate:
    """Reads control state from a callable returning {"state":..., "message":...}.

    Judgement is by internal operation id from the fixed table only.
    """

    def __init__(self, state_reader):
        self._read = state_reader

    def check(self, internal_id):
        if internal_id in GATE_EXEMPT:
            return
        try:
            ctl = self._read() or {}
        except Exception:  # noqa: BLE001 - unreadable control file means run
            ctl = {}
        if str(ctl.get("state", "run")).lower() == "stop":
            msg = str(ctl.get("message") or "").strip()
            raise BridgeError(
                "CONTROL_STOP",
                "[CONTROL STATUS: stop] Operations have been stopped by the user. "
                "This call was refused and nothing was executed. "
                "You may call the control status tool to check the state."
                + (f" Message from the user: {msg}" if msg else ""))


def resolve_external(table, external_name):
    """Fixed-table lookup. No suffix/prefix exceptions."""
    internal = table.get(external_name)
    if internal is None:
        raise BridgeError("UNKNOWN_TOOL", f"unknown tool '{external_name}'")
    return internal


# ---------------------------------------------------------------- observe model
ITEM_LINE = re.compile(r'^\[(\d+)\] (\S+) "(.*?)"(.*)$')
FRONT_LINE = re.compile(r'^Front window: "(.*)" \((.*)\)')


def parse_observe(text):
    """Parse desktop-mcp observe text into a structured observation."""
    fg_title, fg_proc = "", ""
    items = []
    for line in text.splitlines():
        m = FRONT_LINE.match(line)
        if m:
            fg_title, fg_proc = m.group(1), m.group(2)
            continue
        m = ITEM_LINE.match(line)
        if m:
            items.append({
                "n": int(m.group(1)),
                "type": m.group(2),
                "label": m.group(3),
                "extra": m.group(4).strip(),
                "line": line,
            })
    return {"fg_title": fg_title, "fg_proc": fg_proc, "items": items,
            "text": text}


def _identity(item):
    return (item["type"], item["label"])


def _signature(item):
    return (item["type"], item["label"], item["extra"])


def diff_items(old, new):
    """Diff two item lists by identity. Returns (changed, alerts)."""
    old_by = {}
    for it in old:
        old_by.setdefault(_identity(it), []).append(it)
    new_by = {}
    for it in new:
        new_by.setdefault(_identity(it), []).append(it)
    changed = []
    for ident, news in new_by.items():
        olds = old_by.get(ident, [])
        if not olds:
            for it in news:
                changed.append({"kind": "added", "type": it["type"],
                                "label": it["label"], "extra": it["extra"]})
        else:
            for o, n in zip(sorted(olds, key=lambda x: x["n"]),
                            sorted(news, key=lambda x: x["n"])):
                if _signature(o) != _signature(n):
                    changed.append({"kind": "changed", "type": n["type"],
                                    "label": n["label"], "extra": n["extra"]})
            for it in news[len(olds):]:
                changed.append({"kind": "added", "type": it["type"],
                                "label": it["label"], "extra": it["extra"]})
    for ident, olds in old_by.items():
        news = new_by.get(ident, [])
        for it in olds[len(news):]:
            changed.append({"kind": "removed", "type": it["type"],
                            "label": it["label"]})
    return changed


def cap_delta(changed):
    """Apply the delta caps. Returns (entries, more, total_chars)."""
    entries, total = [], 0
    more = False
    for c in changed:
        s = json.dumps(c, ensure_ascii=False)
        if len(entries) >= DELTA_MAX_ENTRIES or total + len(s) > DELTA_MAX_CHARS:
            more = True
            break
        entries.append(c)
        total += len(s)
    if len(changed) > len(entries):
        more = True
    return entries, more, total


# ---------------------------------------------------------------- target store
class TargetStore:
    """Per-session observation history + persistent refs.

    desktop-mcp rebuilds its number table on every observe; a bare number from
    an older observation may silently point at another item. Refs of the form
    <device>:o<rev>:i<n> are resolved through identity matching instead.
    """

    def __init__(self, device):
        self.device = device
        self._sessions = {}  # session -> {"rev": int, "obs": {rev: observation}}
        self._lock = threading.Lock()

    def register(self, session, observation):
        with self._lock:
            st = self._sessions.setdefault(session, {"rev": 0, "obs": {}})
            st["rev"] += 1
            rev = st["rev"]
            st["obs"][rev] = observation
            # keep the last 8 observations per session
            for old in [r for r in st["obs"] if r < rev - 7]:
                del st["obs"][old]
            return rev

    def latest(self, session):
        st = self._sessions.get(session)
        if not st or st["rev"] == 0:
            return 0, None
        return st["rev"], st["obs"][st["rev"]]

    def ref_for(self, rev, n):
        return f"{self.device}:o{rev}:i{n}"

    def annotate(self, session, observation):
        """Return observe text with a ref appended to each item line."""
        rev, _ = self.latest(session)
        out = []
        for line in observation["text"].splitlines():
            m = ITEM_LINE.match(line)
            if m:
                line = line + f"  <{self.ref_for(rev, int(m.group(1)))}>"
            out.append(line)
        header = (f"Observation rev {rev} (device {self.device}). "
                  "Act with target refs (e.g. win_click target=...); "
                  "bare numbers are not accepted.")
        return header + "\n" + "\n".join(out)

    def resolve(self, session, ref):
        """Resolve a ref to a CURRENT item number in the latest observation.

        Raises BridgeError (TARGET_STALE / TARGET_AMBIGUOUS / TARGET_INVALID)
        before anything is sent when the target cannot be identified with
        certainty.
        """
        m = re.match(rf"^{self.device}:o(\d+):i(\d+)$", ref or "")
        if not m:
            raise BridgeError("TARGET_INVALID",
                              f"target must look like {self.device}:o<rev>:i<n>, got '{ref}'")
        rev, n = int(m.group(1)), int(m.group(2))
        st = self._sessions.get(session)
        if not st or rev not in st["obs"]:
            raise BridgeError("TARGET_STALE",
                              f"observation rev {rev} is no longer held; observe again")
        origin = st["obs"][rev]
        origin_item = next((it for it in origin["items"] if it["n"] == n), None)
        if origin_item is None:
            raise BridgeError("TARGET_INVALID", f"no item i{n} in observation rev {rev}")
        latest_rev, latest = self.latest(session)
        if latest is None:
            raise BridgeError("TARGET_STALE", "no observation yet; observe first")
        if rev == latest_rev:
            return n, origin_item
        ident = _identity(origin_item)
        matches = [it for it in latest["items"] if _identity(it) == ident]
        if len(matches) == 1:
            return matches[0]["n"], matches[0]
        if len(matches) == 0:
            raise BridgeError("TARGET_STALE",
                              f"target '{origin_item['label']}' is gone in rev {latest_rev}; observe again")
        # several items share type+label: only an exact signature match saves it
        exact = [it for it in matches if _signature(it) == _signature(origin_item)]
        if len(exact) == 1:
            return exact[0]["n"], exact[0]
        raise BridgeError("TARGET_AMBIGUOUS",
                          f"target '{origin_item['label']}' matches {len(matches)} items in rev {latest_rev}; observe again and pick from the new observation")


# ---------------------------------------------------------------- bridge core
class Bridge2:
    """Transport-independent v2 bridge for one device."""

    def __init__(self, device, table, gate, mcp=None, agent=None,
                 control_reader=None, status_fn=None):
        self.device = device
        self.table = table
        self.gate = gate
        self.mcp = mcp          # McpDownstream or None
        self.agent = agent      # AgentDownstream or None
        self.control_reader = control_reader or (lambda: {"state": "run", "message": ""})
        self.status_fn = status_fn or (lambda: {"device": device})
        self.store = TargetStore(device)
        self.oplog = {}         # op id -> record
        self._op_seq = 0
        self._lock = threading.Lock()  # serialize downstream (shared session)

    # -- helpers ---------------------------------------------------------
    def _new_op(self, internal, args):
        self._op_seq += 1
        op = f"{self.device}:op-{self._op_seq}"
        self.oplog[op] = {"op": op, "action": internal, "args": _safe_args(args),
                          "state": "sent", "verdict": None}
        return op

    def _observe_now(self, session, args=None):
        args = args or {}
        text = self.mcp.call_tool("observe", {k: v for k, v in args.items()
                                              if k in ("window", "ocr")})
        obs = parse_observe(text)
        rev = self.store.register(session, obs)
        return rev, obs

    def _after(self, session, internal, args, done_text, op):
        mode = args.get("after") or ("verify" if args.get("verify") else "delta")
        rec = self.oplog[op]
        if mode == "receipt":
            rec["verdict"] = "receipt"
            first = done_text.split("\n")[0]
            first = first.replace(" Call observe to see the result.", "")
            return {"device": self.device, "action": internal, "op": op,
                    "result": first, "verdict": "sent",
                    "note": "receipt only: the input was sent; the goal is not confirmed"}
        if mode == "verify":
            cond = args.get("verify")
            if not cond:
                raise BridgeError("VERIFY_MISSING",
                                  "after=verify needs a 'verify' argument with saved checks")
            # desktop-agent verify shape: {"action":"verify","checks":[...]}
            if isinstance(cond, dict) and "checks" in cond:
                body = {"action": "verify", **cond}
            elif isinstance(cond, list):
                body = {"action": "verify", "checks": cond}
            else:
                body = {"action": "verify", **(cond if isinstance(cond, dict) else {})}
            res = self.agent.call(body)
            data = res.get("data", {}) if isinstance(res, dict) else {}
            verdict = data.get("verdict") or res.get("verdict") or "unknown"
            rec["verdict"] = verdict
            rec["state"] = "confirmed" if verdict == "pass" else "sent"
            return {"device": self.device, "action": internal, "op": op,
                    "verdict": verdict,
                    "checks": data.get("checks") or res.get("checks"),
                    "evidenceId": data.get("evidenceId") or res.get("evidenceId")}
        # delta
        base_rev, base_obs = self.store.latest(session)
        rev, obs = self._observe_now(session)
        rec["verdict"] = "delta"
        if base_obs is None:
            return {"device": self.device, "action": internal, "op": op,
                    "verdict": "unknown", "rev": rev,
                    "note": "no baseline observation; call observe for the full picture"}
        if (obs["fg_title"], obs["fg_proc"]) != (base_obs["fg_title"], base_obs["fg_proc"]):
            preview = "\n".join(obs["text"].splitlines()[:14])
            return {"device": self.device, "action": internal, "op": op,
                    "verdict": "unknown", "scopeChanged": True,
                    "front": f"{obs['fg_title']} ({obs['fg_proc']})", "rev": rev,
                    "observationPreview": preview,
                    "note": "front window changed; the delta was discarded and this is a short fresh observation"}
        changed = diff_items(base_obs["items"], obs["items"])
        for c in changed:
            if c["kind"] in ("added", "changed"):
                match = next((it for it in obs["items"]
                              if _identity(it) == (c["type"], c["label"])), None)
                if match:
                    c["target"] = self.store.ref_for(rev, match["n"])
        entries, more, _ = cap_delta(changed)
        return {"device": self.device, "action": internal, "op": op,
                "base": base_rev, "rev": rev, "changed": entries, "more": more,
                "alerts": [],
                "note": "an empty delta does not by itself prove success"}

    # -- main entry --------------------------------------------------------
    def call(self, external_name, args=None, session="main"):
        args = args or {}
        internal = resolve_external(self.table, external_name)
        self.gate.check(internal)
        with self._lock:
            return self._dispatch(internal, args, session)

    def _dispatch(self, internal, args, session):
        if internal == "control_status":
            ctl = self.control_reader()
            return {"device": self.device, "state": ctl.get("state", "run"),
                    "message": ctl.get("message", ""),
                    "updated_at": ctl.get("updated_at")}
        if internal == "status":
            return self.status_fn()
        if internal == "result":
            op = args.get("op")
            if op and op in self.oplog:
                return dict(self.oplog[op])
            if op and self.agent is not None:
                res = self.agent.call({"action": "journal", "operationId": op})
                data = res.get("data", res) if isinstance(res, dict) else {}
                entries = data.get("entries") if isinstance(data, dict) else None
                if entries:
                    return {"device": self.device, "op": op, "verdict": "recorded",
                            "journal": data}
            return {"device": self.device, "op": op, "verdict": "unknown",
                    "note": "no record of this operation; a timeout is not proof it did not run. Do not re-send; re-check the goal state instead."}
        if internal == "observe":
            if args.get("since") is not None:
                return self._observe_delta(session, int(args["since"]))
            rev, obs = self._observe_now(session, args)
            return {"device": self.device, "rev": rev,
                    "text": self.store.annotate(session, obs)}
        if internal in ("links", "verify", "ref_put", "open_ref", "commit"):
            return self._agent_tool(internal, args)
        # input actions go through desktop-mcp (win) in the lab server
        return self._input_action(internal, args, session)

    def _observe_delta(self, session, since_rev):
        st = self.store._sessions.get(session, {})
        old = st.get("obs", {}).get(since_rev)
        rev, obs = self.store.latest(session)
        if old is None or obs is None:
            return {"device": self.device, "verdict": "unknown",
                    "note": f"baseline rev {since_rev} not held; observe again for a full picture"}
        if (obs["fg_title"], obs["fg_proc"]) != (old["fg_title"], old["fg_proc"]):
            return {"device": self.device, "scopeChanged": True, "rev": rev,
                    "note": "front window changed since the baseline; observe again"}
        changed = diff_items(old["items"], obs["items"])
        entries, more, _ = cap_delta(changed)
        return {"device": self.device, "base": since_rev, "rev": rev,
                "changed": entries, "more": more}

    def _agent_tool(self, internal, args):
        if self.agent is None:
            raise BridgeError("NOT_AVAILABLE", f"{internal} is not available on this bridge")
        action = {"links": "links", "verify": "verify", "ref_put": "ref-put",
                  "open_ref": "open-ref", "commit": "transaction"}[internal]
        body = {"action": action}
        body.update({k: v for k, v in args.items() if k not in ("after",)})
        if internal == "links":
            body.setdefault("refs", True)
        if internal == "verify":
            res = self.agent.call(body)
            data = res.get("data", {}) if isinstance(res, dict) else {}
            return {"device": self.device,
                    "verdict": data.get("verdict") or res.get("verdict") or "unknown",
                    "checks": data.get("checks") or res.get("checks"),
                    "evidenceId": data.get("evidenceId") or res.get("evidenceId")}
        if internal == "commit":
            body.setdefault("operationId", f"{self.device}:op-{self._op_seq + 1}")
            op = self._new_op(internal, args)
            res = self.agent.call(body)
            data = res.get("data", res)
            self.oplog[op]["verdict"] = data.get("outcome") or data.get("verdict")
            self.oplog[op]["state"] = "confirmed" if self.oplog[op]["verdict"] == "confirmed" else "sent"
            return {"device": self.device, "op": op, "result": data}
        return self.agent.call(body)

    @staticmethod
    def _check_done(done):
        """desktop-mcp reports guard refusals as text, not as MCP errors.
        Surface them as errors so a refused input is never dressed up as a
        delta/receipt that implies it was sent."""
        if isinstance(done, str) and (done.startswith("REFUSED") or done.startswith("ERROR")):
            raise BridgeError("DOWNSTREAM_REFUSED", done.split("\n")[0][:300])
        return done

    def _input_action(self, internal, args, session):
        if self.mcp is None:
            raise BridgeError("NOT_AVAILABLE", f"{internal} is not available on this bridge")
        op = self._new_op(internal, args)
        clean = {k: v for k, v in args.items() if k not in ("after", "verify", "target")}
        if internal == "click":
            if "target" not in args:
                raise BridgeError("TARGET_MISSING",
                                  "win_click needs 'target' (an opaque ref like win:o3:i7); bare numbers are not accepted")
            n, _item = self.store.resolve(session, args["target"])
            done = self.mcp.call_tool("click", {"item": n,
                                                "double": bool(args.get("double")),
                                                "right": bool(args.get("right"))})
        elif internal == "click_point":
            done = self._click_point(args)
        elif internal == "type":
            if args.get("target"):
                n, _item = self.store.resolve(session, args["target"])
                clean["item"] = n
            done = self.mcp.call_tool("type_text", clean)
        elif internal == "key":
            done = self.mcp.call_tool("press_key", {"keys": args["keys"]})
        elif internal == "scroll":
            if args.get("target"):
                n, _item = self.store.resolve(session, args["target"])
                clean["item"] = n
            done = self.mcp.call_tool("scroll", clean)
        elif internal == "focus":
            done = self.mcp.call_tool("focus_window", {"window": args["window"]})
        elif internal == "open_app":
            done = self.mcp.call_tool("open_app", {"name": args["name"]})
        elif internal == "wait_for":
            done = self._check_done(self.mcp.call_tool("wait_for", clean))
            return {"device": self.device, "op": op, "result": done}
        elif internal == "capture":
            # Production extension: when the downstream can return raw MCP
            # content (desktop-mcp screenshot returns text + image blocks),
            # pass the blocks through untouched so the caller actually sees
            # the image. Text-only downstreams (lab mocks) keep the old path.
            if hasattr(self.mcp, "call_tool_content"):
                blocks = self.mcp.call_tool_content("screenshot", clean)
                for b in blocks:
                    if b.get("type") == "text":
                        self._check_done(b.get("text", ""))
                return {"__content__": blocks}
            return {"device": self.device, "op": op,
                    "result": self._check_done(self.mcp.call_tool("screenshot", clean))}
        else:
            raise BridgeError("NOT_AVAILABLE", f"{internal} is not wired in this bridge")
        return self._after(session, internal, args, self._check_done(done), op)

    def _click_point(self, args):
        if self.agent is None:
            raise BridgeError("NOT_AVAILABLE", "click_point needs the agent downstream")
        x, y = args.get("x"), args.get("y")
        if x is None or y is None:
            raise BridgeError("POINT_MISSING", "win_click_point needs x and y")
        if args.get("target") or args.get("image"):
            raise BridgeError("ARG_CONFLICT",
                              "target/image and x/y are mutually exclusive; use win_click for targets")
        body = {"action": "click", "x": int(x), "y": int(y)}
        if args.get("process"):
            body["process"] = args["process"]
        res = self.agent.call(body)
        if isinstance(res, dict) and res.get("ok") is False:
            raise BridgeError("DOWNSTREAM_REFUSED",
                              f"agent click refused: {res.get('code')} {res.get('error')}")
        return f"clicked at ({int(x)},{int(y)})"


def _safe_args(args):
    out = {}
    for k, v in (args or {}).items():
        if k in ("text", "content"):
            out[k] = f"<{len(str(v))} chars>"
        else:
            out[k] = v
    return out
