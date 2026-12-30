"""Tiny synthetic fixed-region test. No desktop, network or actual model."""
import base64
import io
import json
import os
import tempfile
from pathlib import Path
from unittest.mock import patch

from PIL import Image

with patch.dict(os.environ, AHK_ADAPTIVE="1", AHK_MCP_COMPACT="1"):
    import ahk_mcp as mcp


def check(path):
    agent = mcp.ADAPTIVE
    agent.path = path
    target = dict(hwnd=7, pid=8, foreground=True, minimized=False, process="private",
                  className="hidden", x=-10, y=0, width=80, height=80)
    def fake(body):
        if body["action"] == "windows":
            return dict(ok=True, data={"windows": [target]})
        assert body["action"] == "screenshot" and not body["save"]
        buf = io.BytesIO()
        Image.new("RGB", (28, 28), (shade,)*3).save(buf, "PNG")
        return dict(ok=True, data=dict(fg=target, x=-5, y=1, srcWidth=28, srcHeight=28,
                                      image=base64.b64encode(buf.getvalue()).decode()))

    agent.api = fake
    def call(op, profile="lamp", **fields):
        args = dict(op=op, profile=profile, **fields)
        if op == "read":
            args.update(hwnd=7, rect=[-5, 1, 28, 28])
        result = mcp.handle(dict(id=1, method="tools/call", params=dict(name="vision", arguments=args)))["result"]
        assert len(result["content"]) == 1 + int(fields.get("preview", False))
        return json.loads(result["content"][0]["text"])

    for shade, label in [(10,"dim"), (230,"bright"), (12,"dim"), (233,"bright"), (14,"dim"), (235,"bright")]:
        view = call("read", preview=True)
        ticket = view["ticket"]
        trained = call("teach", ticket=ticket, label=label)
        assert trained["ok"], trained
    assert trained["method"] == "formula"
    assert json.loads(mcp.tool_vision({"op":"profile"})["content"][0]["text"])["profiles"] == ["lamp"]
    assert not call("teach", ticket=ticket, label="dim")["ok"]
    del agent._profiles
    shade = 13
    assert call("read") == {"state": "dim"}
    shade = 120
    assert call("read")["state"] == "?"
    target["width"] += 1
    assert not call("read")["ok"]
    target["width"] -= 1
    def teacher(_, frame):
        return "demo" if frame is None else reference
    with patch("ahk_vision.teacher", side_effect=teacher):
        reference = "detected"
        assert call("read", "object", classId=0, frames=2, hz=30)["changes"] == [[0, "detected"]]
        agent.mode = "observe"
        reference = "quiet"
        assert call("read", "object", classId=0)["state"] == "quiet"
        agent.mode = "on"
        assert call("read", "object", classId=0)["state"] == "quiet"
        assert call("profile", "object")["states"] == {"?": 1}
    stats = mcp.tool_vision({"op":"report"})
    groups = json.loads(stats["content"][0]["text"])
    assert sum(g.get("formula", 0) for g in groups) >= 1
    assert sum(g.get("linear", 0) for g in groups) >= 1
    assert sum(g.get("avoided", 0) for g in groups) == 1
    assert sum(g.get("disagreements", 0) for g in groups) == 1
    assert all(g.get("imageB64Bytes", 0) == 0 for g in groups if g.get("provider") == "onnx")
    assert not any(s in path.read_text() for s in ("lamp", "bright", "private", ticket))
    assert call("drop")["dropped"] and not call("profile")["exists"]
    with patch.dict(os.environ, AHK_PERSIST="0"):
        del agent._profiles
        assert not call("profile", "object")["exists"]
        assert call("teach", ticket=call("read", preview=True)["ticket"], label="?")["ok"]
        assert call("profile")["states"] == {"?": 1}
    del agent._profiles
    assert not call("profile")["exists"]
    print("SYMBOLS_OK")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp, patch.dict(os.environ, AHK_PERSIST="1"):
        check(Path(tmp)/"metrics.jsonl")
