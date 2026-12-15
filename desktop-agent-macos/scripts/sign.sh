#!/bin/bash
# sign.sh APP [IDENTITY]  - sign DesktopAgent.app with a stable identity (default "AHK Desktop Agent Local").
# Falls back to ad-hoc ("-") when the identity is missing: that works, but TCC grants are lost on every rebuild.
set -euo pipefail
APP="${1:?usage: sign.sh DesktopAgent.app [IDENTITY]}"
ID="${2:-AHK Desktop Agent Local}"
if ! security find-identity -p codesigning 2>/dev/null | grep -q "\"$ID\""; then
  echo "warning: identity \"$ID\" not found (run scripts/create-signing-identity.sh); signing ad-hoc"
  ID="-"
fi
codesign --force --sign "$ID" --identifier com.thanatos333.ahk.desktop-agent --timestamp=none "$APP"
codesign --verify --verbose=2 "$APP"
echo "designated requirement:"
codesign -d -r- "$APP" 2>&1 | sed -n 's/^designated => /  /p'
