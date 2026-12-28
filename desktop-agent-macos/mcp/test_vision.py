"""Compact offline MCP smoke test with synthetic data. No desktop or input."""
import base64
import io
import json
import os
import tempfile
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import numpy as np
from PIL import Image

with patch.dict(os.environ, AHK_ADAPTIVE="1"):
    import ahk_mcp as mcp
from ahk_vision import detect


def call(op, **args):
    msg = {"id": 1, "method": "tools/call", "params": {"name": "vision", "arguments": dict(op=op, **args)}}
    res = mcp.handle(msg)["result"]
    return json.loads(res["content"][0]["text"])


def exercise(path):
    calls = []
    def fake(body):
        action = body["action"]
        calls.append(action)
        if action == "windows":
            data = dict(windows=[dict(hwnd=7, process="demo", foreground=True, minimized=False,
                                      x=0, y=0, width=120, height=90)])
        elif action == "screenshot":
            dx = (calls.count(action)-1) % 2
            frame = Image.new("RGB", (80, 50))
            frame.paste("red", (10+dx, 10, 20+dx, 20))
            frame.paste("green", (40, 20+dx, 46, 26+dx))
            out = io.BytesIO()
            frame.save(out, "PNG")
            data = dict(x=10, y=5, srcWidth=80, srcHeight=50, fg=dict(hwnd=7, process="demo"),
                        image=base64.b64encode(out.getvalue()).decode())
        elif action == "watch-status":
            data = dict(watches=[])
        else:
            assert action == "watch" and body["add"] and body["watches"][0]["shadow"]
            data = {}
        return dict(ok=True, data=data)
    mcp.ADAPTIVE.api, mcp.ADAPTIVE.path = fake, path
    assert call("guide")["start"]
    args = dict(hwnd=7, rect=[10, 5, 80, 50], frames=2, hz=30, targets=[[10, 10, 10, 10], [40, 20, 6, 6]])
    one = call("scan", **args, workers=1)
    two = call("scan", **args, workers=2)
    assert one["boxes"] == two["boxes"] and two["workers"] == 2, (one, two)
    assert [b[:2] for b in one["boxes"]] == [[11, 10], [40, 21]]
    assert calls.count("screenshot") == 4 and len(call("report")) == 2
    assert not call("scan", **dict(args, hwnd=9))["ok"] and calls.count("screenshot") == 4
    assert call("shadow", detector="demo")["watch"]
    preds = np.zeros((1, 5, 8400), dtype=np.float32)
    preds[0, :, 0] = [320, 320, 64, 64, 0.875]
    session = SimpleNamespace(get_inputs=lambda: [SimpleNamespace(name="image")],
                              run=lambda _, inputs: [preds])
    assert detect(session, Image.new("RGB", (320, 160)), 0) == [144, 64, 32, 32, 0.875]
    print("VISION_OK")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        exercise(Path(tmp)/"metrics.jsonl")
