"""Offline parser comparison. Run with python -I -B -S. No app or input driver."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys

here = Path(__file__).resolve().parent
src = here / "bin/oss"
cases = here / "shortcut-cases.json"
exe = here / "bin/Release/net10.0-windows10.0.19041.0/win-x64/ReflexTickTests.exe"
rows = json.loads(cases.read_text("utf8"))
fingerprint = hashlib.sha256(b"".join(
    f.relative_to(src).as_posix().encode() + b"\0" + f.read_text("utf8").rstrip().encode() + b"\0"
    for f in sorted(src.rglob("*")) if f.suffix in (".py", ".mjs"))).hexdigest()
if fingerprint != "7a9f3439ec55a0a87b05259858284c9a906f56677ef9bb354ea41737fe61578e":
    sys.exit("Missing or changed offline parser sources. See COMPARISON.ja.md.")

ours = json.loads(subprocess.check_output([exe, "--shortcuts", cases]))
js = """
import {quickPlan} from './bin/oss/valen/fast.mjs';
let data = '';
process.stdin.setEncoding('utf8');
for await (const part of process.stdin) data += part;
const results = JSON.parse(data).map(s => {
  const p = quickPlan(s, {desktop:true,mode:'local'});
  if (!p) return null;
  if (p.length !== 2 || p[0].name !== 'key') return 'other';
  return p[0].key.replace('primary+', 'ctrl+');
});
console.log(JSON.stringify(results));
"""
valen = json.loads(subprocess.check_output(
    ["node", "--permission", "--allow-fs-read=./bin/oss/valen", "--input-type=module", "-e", js],
    cwd=here, input=json.dumps([row[2] for row in rows]).encode()))

sys.path.append(str(src))
from freefall.instant import match, InstantError

def freefall(text):
    try:
        intent = match(text, platform="windows", app="Google Chrome")
    except InstantError:
        return None
    if intent is None:
        return None
    if intent.kind != "press":
        return "other"
    return "+".join(intent.keys).replace("control+", "ctrl+")

for name, keys in [("AHK", ours), ("Freefall", [freefall(r[2]) for r in rows]), ("Valen", valen)]:
    counts = {}
    incorrect = []
    for (group, expected, text), actual in zip(rows, keys, strict=True):
        ok = (actual or "-") == expected
        counts[group] = counts.get(group, 0) + int(ok)
        if not ok and actual:
            incorrect.append((text, actual))
    print(name, counts, "unexpected proposals", ascii(incorrect))
print("SHORTCUT_COMPARISON_OK")
