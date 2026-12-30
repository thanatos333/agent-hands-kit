"""One tiny offline path through compact MCP, persistence and shared RGB."""
import json
import mmap
import os
import tempfile
import uuid
from pathlib import Path
from unittest.mock import patch

with patch.dict(os.environ, AHK_ADAPTIVE="1", AHK_MCP_COMPACT="1", AHK_PERSIST="1"):
    import ahk_mcp as mcp
from ahk_library import short
from ahk_vision import shared_features, Pace
from test_adaptive import frame


def run(path):
    agent = mcp.ADAPTIVE
    agent.path = path
    target = dict(hwnd=42, pid=1, process="demo", className="DemoWindow", title="private",
                  foreground=True, cloaked=False, minimized=False, x=0, y=0, width=800, height=450)
    fg = {k: target[k] for k in ("hwnd", "process", "title")}
    fields = dict(status=dict(instanceId="boot", serverVersion="1.16.0"),
                  windows=dict(windows=[target]), screenshot=dict(frame(), fg=fg))
    sent = []

    def fake(body):
        if body["action"] != "sequence":
            return dict(ok=True, data=fields[body["action"]])
        sent.append(body["steps"][1])
        if "selectTab" in sent[-1]:
            return dict(ok=False, code="EXPECT_FAILED")
        return dict(ok=True, data=dict(ok=True, fg=fg, executed=2, totalMs=1))

    def call(op, **extra):
        args = dict(op=op, **extra)
        result = mcp.handle(dict(method="tools/call", params=dict(name="adaptive", arguments=args)))["result"]
        return json.loads(result["content"][0]["text"])

    agent.api = fake
    tools = mcp.handle(dict(method="tools/list"))["result"]["tools"]
    assert len(tools) == 4 and len(mcp.CATALOG) == 18
    assert json.loads(mcp.describe(dict(name="snapshot"))["content"][0]["text"])["name"] == "snapshot"
    assert mcp.dispatch(dict(name="call"))["isError"]
    code = "LeftPane|ctrl+tab|RightPane"
    assert not call("short", hwnd=42, code="LeftPane|ctrl+s|RightPane")["ok"] and not sent
    call("short", hwnd=42, code=code)
    tid = call("short", hwnd=42, code=code)["template"]
    agent.clear()
    target.update(pid=2, x=50)
    bound = call("bind", template=tid, hwnd=42, values=["LeftPane", "RightPane"])
    assert not bound["input"] and len(sent) == 2
    assert call("replay", skill=bound["skill"], hwnd=42)["prediction"] == "cold"
    options = ["LeftPane|tab:Details|RightPane", short(code)[0]]
    assert not call("route", hwnd=42, options=options)["ok"] and len(sent) == 4
    assert call("route", hwnd=42, options=options)["choice"] == 1
    assert call("route", hwnd=42, options=options)["learned"] and len(sent) == 6
    assert all(b"LeftPane" not in f.read_bytes() and b"private" not in f.read_bytes()
               for f in path.parent.iterdir())
    assert call("purge", template="all")["cleared"] and not call("library")["templates"]
    pace = Pace(30)
    for _ in range(6):
        pace.update([[1, 2, 3, 4]], 0.001)
    assert pace.period > pace.base
    uid = uuid.uuid4()
    memory = mmap.mmap(-1, 32)
    memory[:] = uid.bytes_le + bytes([0, 0, 255, 0])*4
    with patch("ahk_vision.mmap.mmap", return_value=memory):
        labels, rgb = shared_features(dict(sharedFrame=uid.hex), 2, 2, True)
        assert labels[0, 0] == 0xf00 and rgb.getpixel((0, 0)) == (255, 0, 0)
    print("SPEED_OK")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        run(Path(tmp)/"metrics.jsonl")
