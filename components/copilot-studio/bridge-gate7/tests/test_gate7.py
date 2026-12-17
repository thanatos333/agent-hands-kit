# Gate 7 tests: watchdog decision, stuck-call detection, gateway call timeouts.
# Runs only throw-away servers on test ports (8784/8785); never touches the real
# bridge (8765), its scheduled task or the Funnel. The restart action is a stub.
#   python -m unittest -v tests.test_gate7      (from bridge-gate7/)
import asyncio
import json
import os
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

import bridge_hardening as bh  # noqa: E402
import bridge_watchdog as wd  # noqa: E402

PY = sys.executable
KEY = "gate7-test-key"
LIVE_PORT = 8765
NOWIN = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def _kill_test_pings(tag: str) -> None:
    subprocess.run(["powershell", "-NoProfile", "-Command",
                    "Get-CimInstance Win32_Process -Filter \"Name='PING.EXE'\" | "
                    f"Where-Object {{ $_.CommandLine -match '{tag}' }} | "
                    "ForEach-Object { Stop-Process -Id $_.ProcessId -Force }"],
                   capture_output=True, timeout=30, creationflags=NOWIN)


def _count_test_pings(tag: str) -> int:
    r = subprocess.run(["powershell", "-NoProfile", "-Command",
                        "@(Get-CimInstance Win32_Process -Filter \"Name='PING.EXE'\" | "
                        f"Where-Object {{ $_.CommandLine -match '{tag}' }}).Count"],
                       capture_output=True, timeout=30, creationflags=NOWIN)
    return int((r.stdout or b"0").decode().strip() or 0)


class Server:
    def __init__(self, port: int, hardened: bool, env: dict | None = None):
        self.port = port
        self.tmp = tempfile.TemporaryDirectory()
        self.mode_file = Path(self.tmp.name) / "mode.txt"
        self.mode_file.write_text("ok", encoding="utf-8")
        args = [PY, str(ROOT / "tests" / "stuck_server.py"), "--port", str(port), "--key", KEY,
                "--mode-file", str(self.mode_file)] + (["--hardened"] if hardened else [])
        e = dict(os.environ)
        e.update(env or {})
        self.err = open(Path(self.tmp.name) / "server.err", "wb")
        self.proc = subprocess.Popen(args, env=e, stdout=subprocess.DEVNULL, stderr=self.err, creationflags=NOWIN)
        deadline = time.time() + 30
        while time.time() < deadline:
            if wd.health(self.health_url, 1).startswith("200"):
                return
            time.sleep(0.3)
        self.stop()
        raise RuntimeError(f"test server on {port} did not start")

    @property
    def url(self):
        return f"http://127.0.0.1:{self.port}/mcp"

    @property
    def health_url(self):
        return f"http://127.0.0.1:{self.port}/health"

    def set_mode(self, m: str):
        self.mode_file.write_text(m, encoding="utf-8")

    def stop(self):
        bh.kill_tree(self.proc.pid)
        try:
            self.proc.wait(10)
        except Exception:  # noqa: BLE001
            pass
        self.err.close()
        self.tmp.cleanup()


async def _call(url, tool, args=None, timeout=60):
    from fastmcp import Client
    from fastmcp.client.transports import StreamableHttpTransport

    t = StreamableHttpTransport(url, headers={"Authorization": "Bearer " + KEY})
    async with Client(t, timeout=timeout) as c:
        r = await c.call_tool(tool, args or {}, raise_on_error=False)
        return r.is_error, wd._text(r)


def call(url, tool, args=None, timeout=60):
    t0 = time.monotonic()
    err, txt = asyncio.run(_call(url, tool, args, timeout))
    return err, txt, time.monotonic() - t0


# ------------------------------------------------------------------ pure logic
class DecideTests(unittest.TestCase):
    P = wd.Policy(threshold=2, cooldown_s=900, max_per_day=6)

    def test_two_consecutive_failures_restart(self):
        s, a = wd.decide({}, False, 1000, self.P, "d1")
        self.assertEqual((a, s["failures"]), ("fail", 1))
        s, a = wd.decide(s, False, 1300, self.P, "d1")
        self.assertEqual((a, s["failures"], s["restarts_today"], s["last_restart"]), ("restart", 0, 1, 1300))

    def test_success_resets_counter(self):
        s, _ = wd.decide({}, False, 1000, self.P, "d1")
        s, a = wd.decide(s, True, 1300, self.P, "d1")
        self.assertEqual((a, s["failures"]), ("ok", 0))
        s, a = wd.decide(s, False, 1600, self.P, "d1")
        self.assertEqual(a, "fail")

    def test_cooldown_suppresses_second_restart(self):
        s = {"failures": 1, "last_restart": 1000.0, "restarts_today": 1, "day": "d1"}
        s, a = wd.decide(s, False, 1000 + 600, self.P, "d1")
        self.assertEqual(a, "cooldown")
        s, a = wd.decide(s, False, 1000 + 901, self.P, "d1")
        self.assertEqual(a, "restart")

    def test_daily_limit_and_rollover(self):
        s = {"failures": 1, "last_restart": 0.0, "restarts_today": 6, "day": "d1"}
        s2, a = wd.decide(s, False, 50000, self.P, "d1")
        self.assertEqual(a, "limit")
        s3, a = wd.decide(s, False, 50000, self.P, "d2")
        self.assertEqual((a, s3["restarts_today"]), ("restart", 1))

    def test_threshold_one(self):
        s, a = wd.decide({}, False, 1000, wd.Policy(1, 900, 6), "d1")
        self.assertEqual(a, "restart")


class BudgetTests(unittest.TestCase):
    def test_budgets(self):
        self.assertEqual(bh.call_budget("observe", {}), bh.DEFAULT_CALL_TIMEOUT)
        self.assertEqual(bh.call_budget("run_powershell", {"timeout_seconds": 300}), 300 + bh.GRACE_SECONDS)
        self.assertEqual(bh.call_budget("run_powershell", {"timeout_seconds": 5000}), 600 + bh.GRACE_SECONDS)
        self.assertEqual(bh.call_budget("run_powershell", {"timeout_seconds": 30}), bh.DEFAULT_CALL_TIMEOUT)
        self.assertEqual(bh.call_budget("sc_batch", {}), bh.LONG_CALL_TIMEOUT)
        self.assertEqual(bh.call_budget("wait_for", {"timeout_ms": 200000}), 200 + bh.GRACE_SECONDS)
        self.assertEqual(bh.call_budget("key_hold", {"ms": 15000}), bh.DEFAULT_CALL_TIMEOUT)
        self.assertLessEqual(bh.call_budget("x", {"timeout_ms": 10 ** 9}), bh.MAX_CALL_TIMEOUT)


# ------------------------------------------------------------------ PowerShell runner
class PowerShellRunnerTests(unittest.TestCase):
    def test_grandchild_holding_pipe(self):
        """Old runner hangs past its timeout; new one returns and kills the tree."""
        tag = "127.0.0.1 -w 1001"
        cmd = "ping -n 45 -w 1001 127.0.0.1"
        try:
            # legacy behaviour (copy of the old gateway's run_powershell core)
            box = {}

            def legacy():
                try:
                    subprocess.run(["powershell", "-NoProfile", "-NonInteractive", "-Command", cmd],
                                   capture_output=True, timeout=5, creationflags=NOWIN)
                    box["r"] = "finished"
                except subprocess.TimeoutExpired:
                    box["r"] = "timeout"

            th = threading.Thread(target=legacy, daemon=True)
            t0 = time.monotonic()
            th.start()
            th.join(15)
            legacy_stuck = th.is_alive()
            print(f"\n  legacy subprocess.run(timeout=5): still blocked after {time.monotonic() - t0:.1f}s = {legacy_stuck}")
            _kill_test_pings(tag)
            th.join(10)
            print(f"  legacy returned after killing ping: {box.get('r')} at {time.monotonic() - t0:.1f}s")
            self.assertTrue(legacy_stuck, "expected the old runner to hang while ping holds the pipe")

            t0 = time.monotonic()
            out = bh.run_ps_blocking(cmd, 5)
            dt = time.monotonic() - t0
            time.sleep(1)
            left = _count_test_pings(tag)
            print(f"  new run_ps_blocking(timeout=5): {out!r} in {dt:.1f}s, ping left={left}")
            self.assertEqual(out, "error: command timed out")
            self.assertLess(dt, 12)
            self.assertEqual(left, 0)
        finally:
            _kill_test_pings(tag)

    def test_normal_output_unchanged(self):
        out = bh.run_ps_blocking("Write-Output 'hello'; Write-Error 'oops' 2>$null; exit 3", 30)
        self.assertTrue(out.startswith("exit=3\nhello"), out)
        out = bh.run_ps_blocking("'\u65e5\u672c\u8a9e'", 30)
        self.assertIn("\u65e5\u672c\u8a9e", out)


# ------------------------------------------------------------------ watchdog vs stuck server
class WatchdogStuckServerTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.srv = Server(8784, hardened=False)
        cls.tmp = tempfile.TemporaryDirectory()
        cls.key = Path(cls.tmp.name) / "key.txt"
        cls.key.write_text(KEY, encoding="utf-8")

    @classmethod
    def tearDownClass(cls):
        cls.srv.stop()
        cls.tmp.cleanup()

    def run_wd(self, name, *extra):
        d = Path(self.tmp.name) / name
        d.mkdir(exist_ok=True)
        args = ["--url", self.srv.url, "--key-file", str(self.key), "--state", str(d / "state.json"),
                "--log", str(d / "watchdog.log"), "--probe-timeout", "4", "--threshold", "2", *extra]
        t0 = time.monotonic()
        rc = wd.main(args)
        return rc, time.monotonic() - t0, (d / "watchdog.log").read_text(encoding="utf-8"), \
            json.loads((d / "state.json").read_text(encoding="utf-8"))

    def test_a_ok(self):
        self.srv.set_mode("ok")
        rc, dt, log, st = self.run_wd("ok")
        self.assertEqual((rc, st["failures"]), (0, 0))
        self.assertIn("check OK", log)

    def test_b_hang_detected_restart_stub_and_recovery(self):
        d = Path(self.tmp.name) / "hang"
        d.mkdir(exist_ok=True)
        marker = d / "restarted.txt"
        stub = d / "stub_restart.py"
        stub.write_text(
            "import sys, pathlib, time\n"
            f"pathlib.Path(r'{marker}').write_text(time.strftime('%H:%M:%S'))\n"
            f"pathlib.Path(r'{self.srv.mode_file}').write_text('ok')\n"
            "print('stub restart done')\n", encoding="utf-8")
        restart = json.dumps([PY, str(stub)])
        self.srv.set_mode("hang")
        self.assertTrue(wd.health(self.srv.health_url, 3).startswith("200"))  # /health keeps answering
        rc1, dt1, log, st = self.run_wd("hang", "--restart-cmd", restart)
        self.assertEqual((rc1, st["failures"]), (1, 1))
        self.assertIn("health OK but tool call failed", log)
        self.assertFalse(marker.exists())
        self.assertLess(dt1, 30)
        rc2, dt2, log, st = self.run_wd("hang", "--restart-cmd", restart)
        self.assertIn("action=restart", log)
        self.assertIn("RESTART result: exit=0 stub restart done", log)
        self.assertTrue(marker.exists())
        rc3, dt3, log, st = self.run_wd("hang", "--restart-cmd", restart)
        self.assertEqual((rc3, st["failures"], st["restarts_today"]), (0, 0, 1))
        print(f"\n  hang: check1 {dt1:.1f}s fail, check2 {dt2:.1f}s restart(stub), check3 {dt3:.1f}s ok")
        # a fourth and fifth failure inside the cooldown must not restart again
        self.srv.set_mode("hang")
        self.run_wd("hang", "--restart-cmd", restart)
        rc5, _, log, st = self.run_wd("hang", "--restart-cmd", restart)
        self.assertIn("action=cooldown", log.splitlines()[-2] + log.splitlines()[-1])
        self.assertEqual(st["restarts_today"], 1)
        self.srv.set_mode("ok")

    def test_c_dry_run_does_not_execute(self):
        d = Path(self.tmp.name) / "dry"
        d.mkdir(exist_ok=True)
        marker = d / "should_not_exist.txt"
        restart = json.dumps([PY, "-c", f"open(r'{marker}','w').write('x')"])
        self.srv.set_mode("error")
        self.run_wd("dry", "--dry-run", "--restart-cmd", restart)
        rc, dt, log, st = self.run_wd("dry", "--dry-run", "--restart-cmd", restart)
        self.assertIn("RESTART decided (dry-run, not executed)", log)
        self.assertFalse(marker.exists())
        self.srv.set_mode("ok")

    def test_d_user_stop_is_not_a_failure(self):
        self.srv.set_mode("stop")
        rc, dt, log, st = self.run_wd("stop")
        self.assertEqual(rc, 0)
        self.assertIn("user stop flag set", log)
        self.srv.set_mode("ok")

    def test_e_hang_all_and_pause(self):
        self.srv.set_mode("hang_all")
        rc, dt, log, st = self.run_wd("hangall", "--dry-run")
        self.assertEqual(rc, 1)
        (Path(self.tmp.name) / "hangall" / "watchdog.pause").write_text("", encoding="utf-8")
        rc, dt, log, st2 = self.run_wd("hangall", "--dry-run")
        self.assertIn("paused", log.splitlines()[-1])
        self.assertEqual(st2["failures"], 1)  # unchanged while paused
        self.srv.set_mode("ok")

    def test_f_server_down(self):
        d = Path(self.tmp.name) / "down"
        d.mkdir(exist_ok=True)
        rc = wd.main(["--url", "http://127.0.0.1:8786/mcp", "--key-file", str(self.key), "--state", str(d / "s.json"),
                      "--log", str(d / "w.log"), "--probe-timeout", "4", "--dry-run"])
        self.assertEqual(rc, 1)
        self.assertIn("health also failing", (d / "w.log").read_text(encoding="utf-8"))


# ------------------------------------------------------------------ hardened server: call timeouts
class HardenedServerTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.srv = Server(8785, hardened=True, env={"GW_CALL_TIMEOUT": "3", "GW_TIMEOUT_GRACE": "3"})

    @classmethod
    def tearDownClass(cls):
        cls.srv.stop()

    def test_a_async_hang_times_out(self):
        err, txt, dt = call(self.srv.url, "hang_async")
        print(f"\n  hang_async -> error={err} in {dt:.1f}s")
        self.assertTrue(err)
        self.assertIn("[gateway timeout]", txt)
        self.assertLess(dt, 8)

    def test_b_sync_hang_times_out_and_others_continue(self):
        res = {}

        def bg():
            res["hang"] = call(self.srv.url, "hang_sync", {"seconds": 40})

        th = threading.Thread(target=bg)
        th.start()
        time.sleep(1.0)
        quick = [call(self.srv.url, "quick") for _ in range(3)]
        th.join(20)
        self.assertFalse(th.is_alive())
        err, txt, dt = res["hang"]
        print(f"\n  hang_sync(40s) -> error={err} in {dt:.1f}s; quick calls meanwhile: "
              + ", ".join(f"{q[2]:.2f}s" for q in quick))
        self.assertTrue(err)
        self.assertIn("[gateway timeout]", txt)
        self.assertLess(dt, 8)
        for q in quick:
            self.assertEqual(q[:2], (False, "quick-ok"))
            self.assertLess(q[2], 3)

    def test_c_many_stuck_threads_do_not_starve(self):
        """45 blocked worker threads (> anyio default 40) and new calls still run."""
        ths = [threading.Thread(target=lambda: call(self.srv.url, "hang_sync", {"seconds": 25})) for _ in range(45)]
        for t in ths:
            t.start()
        time.sleep(6)  # all of them have timed out at the gateway but their threads still sleep
        err, txt, dt = call(self.srv.url, "quick")
        err2, txt2, dt2 = call(self.srv.url, "pc_status")
        st = json.loads(call(self.srv.url, "stats")[1])
        print(f"\n  after 45 stuck sync calls: quick {dt:.2f}s, pc_status {dt2:.2f}s, stats={st}")
        for t in ths:
            t.join(30)
        self.assertEqual((err, txt), (False, "quick-ok"))
        self.assertFalse(err2)
        self.assertLess(dt, 3)
        self.assertGreaterEqual(st["timeouts"], 45)

    def test_d_run_powershell_grandchild(self):
        tag = "127.0.0.1 -w 1002"
        try:
            err, txt, dt = call(self.srv.url, "run_powershell",
                                {"command": "ping -n 45 -w 1002 127.0.0.1", "timeout_seconds": 5})
            print(f"\n  run_powershell(ping, timeout 5) -> {txt!r} in {dt:.1f}s")
            self.assertFalse(err)
            self.assertEqual(txt, "error: command timed out")
            self.assertLess(dt, 12)
            err, txt, dt = call(self.srv.url, "run_powershell", {"command": "Write-Output gate7", "timeout_seconds": 20})
            self.assertEqual(txt.strip(), "exit=0\ngate7")
        finally:
            _kill_test_pings(tag)

    def test_e_watchdog_sees_timeout_as_failure(self):
        tmp = tempfile.TemporaryDirectory()
        try:
            k = Path(tmp.name) / "k.txt"
            k.write_text(KEY, encoding="utf-8")
            self.srv.set_mode("hang")
            rc = wd.main(["--url", self.srv.url, "--key-file", str(k), "--state", str(Path(tmp.name) / "s.json"),
                          "--log", str(Path(tmp.name) / "w.log"), "--probe-timeout", "10", "--dry-run"])
            log = (Path(tmp.name) / "w.log").read_text(encoding="utf-8")
            self.assertEqual(rc, 1)
            self.assertIn("[gateway timeout]", log)
        finally:
            self.srv.set_mode("ok")
            tmp.cleanup()


class LiveBridgeUntouched(unittest.TestCase):
    def test_live_port_not_used(self):
        for p in (8784, 8785, 8786):
            self.assertNotEqual(p, LIVE_PORT)


if __name__ == "__main__":
    unittest.main(verbosity=2)
