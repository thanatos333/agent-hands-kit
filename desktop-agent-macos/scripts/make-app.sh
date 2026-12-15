#!/bin/bash
# make-app.sh BINARY OUTDIR -> OUTDIR/DesktopAgent.app (unsigned; sign it with sign.sh or codesign -s -)
# A bundle gives the binary a stable identity (bundle id) for TCC and keeps Info.plist next to it.
set -euo pipefail
BIN="${1:?usage: make-app.sh BINARY OUTDIR}"
OUT="${2:?usage: make-app.sh BINARY OUTDIR}"
HERE="$(cd "$(dirname "$0")" && pwd)"
VERSION="$("$BIN" version 2>/dev/null | awk '{print $2}' || true)"
VERSION="${VERSION:-0.0.0}"
APP="$OUT/DesktopAgent.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/desktop-agent"
chmod 755 "$APP/Contents/MacOS/desktop-agent"
sed "s/@VERSION@/$VERSION/g" "$HERE/Info.plist.in" > "$APP/Contents/Info.plist"
echo "made $APP (version $VERSION)"
