#!/bin/bash
# Windows 版を build/windows/LivePilot.exe に作る（Mac の上でビルドできる）。
# .NET を入れていない Windows でも動く、単体の exe になる。ARCH=arm64 で ARM 版。
set -euo pipefail
cd "$(dirname "$0")/.."
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
ARCH="${ARCH:-x64}"
OUT="build/windows-$ARCH"
dotnet test windows/LivePilot.Core.Tests
rm -rf "$OUT"
dotnet publish windows/LivePilot.Windows -c Release -r "win-$ARCH" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o "$OUT"
echo "できました: $OUT/LivePilot.exe"
