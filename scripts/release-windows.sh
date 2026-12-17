#!/bin/bash
# Windows 版をビルドし、GitHub の Release に載せる。install.ps1 はここに載せた zip を取りに来る。
#   ./scripts/release-windows.sh          # windows/LivePilot.Windows/LivePilot.Windows.csproj の Version で出す
# 同じ版の Release がすでにあるときは、zip だけ入れ替える。
set -euo pipefail
cd "$(dirname "$0")/.."
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' windows/LivePilot.Windows/LivePilot.Windows.csproj)
[ -n "$VERSION" ] || { echo "csproj から Version を読めませんでした" >&2; exit 1; }
TAG="v$VERSION"
FILES=()
for ARCH in x64 arm64; do
  ARCH=$ARCH ./scripts/build-windows.sh
  ZIP="build/livepilot-$VERSION-win-$ARCH.zip"
  rm -f "$ZIP"
  (cd "build/windows-$ARCH" && zip -q -9 "../$(basename "$ZIP")" LivePilot.exe)
  FILES+=("$ZIP")
done
if gh release view "$TAG" >/dev/null 2>&1; then
  gh release upload "$TAG" "${FILES[@]}" --clobber
else
  gh release create "$TAG" "${FILES[@]}" --title "LivePilot $VERSION" --notes "Windows へのインストール（PowerShell）:

\`\`\`powershell
irm https://raw.githubusercontent.com/kazuya83/LivePilot/main/install.ps1 | iex
\`\`\`

Mac 版は README の手順でビルドしてください。"
fi
echo "Release $TAG に載せました: ${FILES[*]}"
