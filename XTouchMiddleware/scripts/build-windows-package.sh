#!/usr/bin/env bash
# Builds a ready-to-install Windows package (zip) of X-Touch Middleware: service + desktop app (framework-dependent,
# win-x64), the icon, Install.ps1 and the Windows test script. Runs on Windows (Git Bash/WSL), Linux or macOS.
#   scripts/build-windows-package.sh [output-dir]
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:-$repo/out/package}"
stage="$out/XTouchMiddleware-win-x64"
rm -rf "$stage" && mkdir -p "$stage"
dotnet publish "$repo/src/XTouch.Service" -c Release -r win-x64 --no-self-contained -o "$stage/service" --nologo -p:DebugType=none
dotnet publish "$repo/src/XTouch.UI" -c Release -r win-x64 --no-self-contained -o "$stage/ui" --nologo -p:DebugType=none
cp "$repo/src/XTouch.UI/Assets/xtouch.ico" "$stage/xtouch.ico"
cp "$repo/scripts/Install-Package.ps1" "$stage/Install.ps1"
cp "$repo/scripts/Test-OnWindows.ps1" "$stage/Test-OnWindows.ps1"
printf 'X-Touch Middleware for Windows\r\n\r\n1. Unzip this folder.\r\n2. Right-click Install.ps1 > Run with PowerShell (or: powershell -ExecutionPolicy Bypass -File .\\Install.ps1).\r\n3. Open "X-Touch Middleware" from the desktop.\r\n\r\nNeeds the .NET 10 runtimes (included with the .NET 10 SDK).\r\nTest-OnWindows.ps1 -SkipTests checks MIDI ports and the running service.\r\n' > "$stage/README.txt"
(cd "$out" && rm -f XTouchMiddleware-win-x64.zip && zip -qr XTouchMiddleware-win-x64.zip XTouchMiddleware-win-x64)
echo "$out/XTouchMiddleware-win-x64.zip"
