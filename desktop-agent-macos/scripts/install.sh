#!/bin/bash
# install.sh [DesktopAgent.app]  - install for the current user and start at login (LaunchAgent).
#   app      -> ~/tools/desktop-agent/DesktopAgent.app   (same base dir as Windows: token.txt, logs/, shots/, STOP)
#   service  -> ~/Library/LaunchAgents/com.thanatos333.ahk.desktop-agent.plist
# install.sh --uninstall  stops and removes the LaunchAgent (the app folder and token stay).
set -euo pipefail
LABEL=com.thanatos333.ahk.desktop-agent
PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"
BASE="${DESKTOP_AGENT_DIR:-$HOME/tools/desktop-agent}"
if [ "${1:-}" = "--uninstall" ]; then
  launchctl bootout "gui/$(id -u)/$LABEL" 2>/dev/null || true
  rm -f "$PLIST"; echo "LaunchAgent removed"; exit 0
fi
SRC="${1:-$(cd "$(dirname "$0")/.." && pwd)/dist/DesktopAgent.app}"
[ -d "$SRC" ] || { echo "no app at $SRC"; exit 1; }
mkdir -p "$BASE" "$BASE/logs" "$HOME/Library/LaunchAgents"
launchctl bootout "gui/$(id -u)/$LABEL" 2>/dev/null || true
rm -rf "$BASE/DesktopAgent.app"
ditto "$SRC" "$BASE/DesktopAgent.app"
# Downloaded (not built here)? Remove the quarantine flag so Gatekeeper does not block the unnotarized app.
xattr -dr com.apple.quarantine "$BASE/DesktopAgent.app" 2>/dev/null || true
cat > "$PLIST" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$LABEL</string>
  <key>ProgramArguments</key>
  <array><string>$BASE/DesktopAgent.app/Contents/MacOS/desktop-agent</string><string>serve</string></array>
  <key>EnvironmentVariables</key>
  <dict><key>DESKTOP_AGENT_DIR</key><string>$BASE</string></dict>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
  <key>ProcessType</key><string>Interactive</string>
  <key>LimitLoadToSessionType</key><string>Aqua</string>
  <key>StandardOutPath</key><string>$BASE/logs/launchd.out.log</string>
  <key>StandardErrorPath</key><string>$BASE/logs/launchd.err.log</string>
</dict>
</plist>
EOF
launchctl bootstrap "gui/$(id -u)" "$PLIST"
sleep 1
"$BASE/DesktopAgent.app/Contents/MacOS/desktop-agent" status || true
cat <<'EOT'

First run: grant BOTH permissions to "DesktopAgent" (System Settings > Privacy & Security):
  - Accessibility      (input, window focus, UI tree)
  - Screen Recording   (screenshots, window titles)
macOS lists the app after it first asks; or press "+" and pick ~/tools/desktop-agent/DesktopAgent.app.
Then restart it:  launchctl kickstart -k gui/$(id -u)/com.thanatos333.ahk.desktop-agent
Check:            ~/tools/desktop-agent/DesktopAgent.app/Contents/MacOS/desktop-agent status
EOT
