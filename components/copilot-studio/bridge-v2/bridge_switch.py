#!/usr/bin/env python3
"""The single sanctioned entry point for production bridge route changes
(BRIDGE-UX.md section 7-3). Nothing else may rewrite the public route.

Safety contract:
- Before any change, the expected device id, current route and config
  version are verified three ways: the on-disk route state, the change
  manifest's expectation, and a live strengthened check (bridge_check).
- Any mismatch, unreadable state, or failed check aborts with ZERO changes.
- Changes are exclusive (lock file); a second concurrent run is refused.
- The new route is written atomically; the live check runs again after the
  switch; on failure the previous route is restored (rollback) and reported.
- Default is dry-run: plan only, no mutation.
- Every decision is appended to an audit log; `change_calls` counts actual
  state mutations so tests can prove a refused run changed nothing.

The route state is a JSON file abstraction so the whole flow can be
fault-injection tested against a dummy production layout without touching
the real bridge or Funnel.
"""
import json
import os
import time


class SwitchRefused(Exception):
    pass


class BridgeSwitch:
    def __init__(self, state_path, checker, audit_path=None):
        """checker: callable(route_state) -> {"ok": bool, "device_id": str, ...}"""
        self.state_path = state_path
        self.checker = checker
        self.audit_path = audit_path or (state_path + ".audit.jsonl")
        self.change_calls = 0

    # -- internals ---------------------------------------------------------
    def _audit(self, event, **fields):
        rec = {"ts": time.strftime("%Y-%m-%dT%H:%M:%S"), "event": event, **fields}
        with open(self.audit_path, "a", encoding="utf-8") as f:
            f.write(json.dumps(rec, ensure_ascii=False) + "\n")

    def _read_state(self):
        with open(self.state_path, encoding="utf-8-sig") as f:
            return json.load(f)

    def _write_state(self, state):
        tmp = self.state_path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(state, f, ensure_ascii=False, indent=1)
        os.replace(tmp, self.state_path)
        self.change_calls += 1

    def _check(self, state):
        """Run the live checker; an exception is a failed check, never a pass."""
        try:
            return self.checker(state) or {"ok": False, "error": "empty check result"}
        except Exception as e:  # noqa: BLE001
            return {"ok": False, "error": f"checker raised: {e}"}

    # -- main ---------------------------------------------------------------
    def run(self, manifest, apply=False):
        """manifest: {"device_id":..., "expect": {...route fields...},
                      "candidate": {...route fields...}}"""
        lock_path = self.state_path + ".lock"
        try:
            fd = os.open(lock_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            os.close(fd)
        except FileExistsError:
            self._audit("refused", reason="parallel run in progress")
            raise SwitchRefused("another switch is in progress (lock present)")
        try:
            return self._run_locked(manifest, apply)
        finally:
            try:
                os.unlink(lock_path)
            except OSError:
                pass

    def _run_locked(self, manifest, apply):
        try:
            state = self._read_state()
        except Exception as e:  # noqa: BLE001
            self._audit("refused", reason=f"state unreadable: {e}")
            raise SwitchRefused(f"route state unreadable: {e}")
        # 0. a previous run died mid-switch: the route is unverified. Refuse
        #    until a human (or an explicit rollback) clears it.
        if state.get("pending_verify"):
            self._audit("refused", reason="previous switch left pending_verify set")
            raise SwitchRefused("route state has pending_verify set: a previous switch "
                                "was interrupted; verify or roll back manually first")
        # 1. device identity: state vs manifest
        if state.get("device_id") != manifest.get("device_id"):
            self._audit("refused", reason="device_id mismatch (state vs manifest)",
                        state_device=state.get("device_id"),
                        manifest_device=manifest.get("device_id"))
            raise SwitchRefused("device_id mismatch between route state and manifest")
        # 2. current route vs manifest expectation (all fields)
        route = state.get("route", {})
        for k, v in (manifest.get("expect") or {}).items():
            if route.get(k) != v:
                self._audit("refused", reason=f"route field mismatch: {k}",
                            expected=v, actual=route.get(k))
                raise SwitchRefused(f"current route field '{k}' is {route.get(k)!r}, expected {v!r}")
        # 3. live check of the CURRENT route
        live = self._check(state)
        if not live.get("ok"):
            self._audit("refused", reason="pre-change live check failed", live=live)
            raise SwitchRefused(f"pre-change live check failed: {live}")
        if live.get("device_id") not in (None, manifest.get("device_id")):
            self._audit("refused", reason="live device mismatch", live=live)
            raise SwitchRefused("live endpoint answered with a different device id")
        if not apply:
            self._audit("dry_run", device_id=manifest.get("device_id"))
            return {"ok": True, "dry_run": True, "changes": 0,
                    "plan": {"from": route, "to": manifest.get("candidate")}}
        # 4. apply candidate (marked pending_verify), then verify; rollback
        #    on failure. If this process dies between the two writes, the
        #    pending_verify marker makes the next run refuse (step 0).
        previous = json.loads(json.dumps(state))
        candidate_state = dict(state)
        candidate_state["route"] = dict(manifest["candidate"])
        candidate_state["generation"] = int(state.get("generation", 0)) + 1
        candidate_state["pending_verify"] = True
        self._write_state(candidate_state)
        self._audit("applied", generation=candidate_state["generation"])
        live2 = self._check(candidate_state)
        if not live2.get("ok") or live2.get("device_id") not in (None, manifest.get("device_id")):
            self._write_state(previous)
            self._audit("rolled_back", reason="post-change check failed", live=live2)
            return {"ok": False, "rolled_back": True, "changes": self.change_calls,
                    "reason": "post-change check failed; previous route restored"}
        verified_state = dict(candidate_state)
        del verified_state["pending_verify"]
        self._write_state(verified_state)
        self._audit("verified", generation=candidate_state["generation"])
        return {"ok": True, "dry_run": False, "changes": self.change_calls,
                "generation": candidate_state["generation"]}
