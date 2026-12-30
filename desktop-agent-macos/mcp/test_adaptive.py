"""Tiny offline contract test. No desktop, agent, network or real user data."""
import base64
import io
import json
import os
import tempfile
from pathlib import Path
from unittest.mock import patch

from PIL import Image

with patch.dict(os.environ, AHK_ADAPTIVE="1"):
    import ahk_mcp as mcp
from ahk_adaptive import report


def frame(mark=False):
    buf = io.BytesIO()
    image = Image.new("RGB", (800, 450))
    if mark:
        image.putpixel((200, 200), (255, 255, 255))
    image.save(buf, "JPEG")
    return dict(width=800, height=450, srcWidth=1600, srcHeight=900, x=-1600, y=0,
                image=base64.b64encode(buf.getvalue()).decode())


def exercise(path):
    target = dict(hwnd=12, pid=2, process="demo", title="private", foreground=True, x=-1600,
                  y=0, width=1600, height=900, className="demo", cloaked=False, minimized=False)
    fg = {k: target[k] for k in ("hwnd", "process", "title")}
    fields = {"status": dict(serverVersion="1.16.0", instanceId="boot"),
              "windows": {"windows": [target]}, "screenshot": dict(frame(), fg=fg)}
    calls = []

    def api(body):
        calls.append(body["action"])
        if body["action"] == "sequence":
            steps = body["steps"]
            assert body["hwnd"] == 12 and steps[0]["not"] and steps[1]["expect"]
            if fail:
                return {"ok": False, "code": "EXPECT_FAILED", "detail": {"executed": 1}}
            return {"ok": True, "data": dict(ok=True, executed=len(steps), fg=fg, totalMs=3)}
        return {"ok": True, "data": fields[body["action"]]}

    def call(name="adaptive", **args):
        msg = dict(method="tools/call", id=1, params=dict(name=name, arguments=args))
        return json.loads(mcp.handle(msg)["result"]["content"][0]["text"])

    a = mcp.ADAPTIVE
    a.api, a.path = api, path
    fail = False
    first = call("screenshot")
    assert first["size"][0]*first["size"][1] <= 320000
    assert call("screenshot")["view"] == "unchanged"
    fields["screenshot"].update(frame(True))
    crop = call("screenshot")
    assert crop["view"] == "crop" and crop["origin"][0] < 0 and crop["pixelScale"] == [2, 2]
    assert call("screenshot", full=True)["size"] == [800, 450]

    step = dict(do="key", chord="ctrl+f", precond={"uiaText": "home"}, expect={"uiaText": "find"})
    back = dict(do="key", chord="esc", precond=step["expect"], expect=step["precond"])
    assert call(op="run", hwnd=12, steps=[step])["verified"] == 1
    chain = call(op="run", hwnd=12, steps=[back])["chain"]
    again = dict(op="replay", hwnd=12, skill=chain)
    assert call(**again)["prediction"] == "cold"
    assert call(**again)["prediction"] == "hit" and calls[-1] == "sequence"
    fail = True
    n = calls.count("sequence")
    assert not call(**again)["retryAllowed"] and calls.count("sequence") == n+1
    fail = False
    assert call(**again)["prediction"] == "cold"
    n = calls.count("sequence")
    target["pid"] = 7
    assert not call(**again)["ok"]
    assert not call(op="run", hwnd=12, steps=[dict(step, chord="ctrl+s")])["ok"]
    fields["status"]["instanceId"] = "new"
    assert not call(**again)["ok"] and not call(op="list")["skills"]
    assert calls.count("sequence") == n
    rows = report(path)
    assert sum(row["skippedShots"] for row in rows) == 1
    assert "private" not in path.read_text() and "ctrl+f" not in path.read_text()
    print("ADAPTIVE_OK", rows[0], rows[2])


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        exercise(Path(tmp)/"metrics.jsonl")
