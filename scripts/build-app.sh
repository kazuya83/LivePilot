#!/bin/bash
# LivePilot.app を build/ に作る。SIGN_ID で署名に使う証明書を選べる（無ければその場かぎりの署名）。
set -euo pipefail
cd "$(dirname "$0")/.."
swift build -c release
APP=build/LivePilot.app
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS"
cp .build/release/LivePilot "$APP/Contents/MacOS/LivePilot"
cp Resources/Info.plist "$APP/Contents/Info.plist"
ID="${SIGN_ID:-$(security find-identity -v -p codesigning 2>/dev/null | awk -F'"' '/Apple Development|Developer ID Application/{print $2; exit}')}"
codesign --force --sign "${ID:--}" "$APP"
echo "できました: $APP （署名: ${ID:-その場かぎり}）"
