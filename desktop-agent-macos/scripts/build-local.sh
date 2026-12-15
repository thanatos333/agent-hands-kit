#!/bin/bash
# build-local.sh - build on the Mac itself with only the Xcode Command Line Tools (xcode-select --install).
# Runs the protocol tests, builds a release binary for this Mac, wraps it in DesktopAgent.app and signs it
# with the stable local identity when it exists (scripts/create-signing-identity.sh).
set -euo pipefail
cd "$(dirname "$0")/.."
swift --version
swift test
swift build -c release
BIN="$(swift build -c release --show-bin-path)/desktop-agent"
scripts/make-app.sh "$BIN" dist
scripts/sign.sh dist/DesktopAgent.app
echo "next: scripts/install.sh dist/DesktopAgent.app"
