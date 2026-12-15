#!/usr/bin/env bash
# Builds a ready-to-install Windows package (zip) of X-Touch Middleware: service + desktop app (self-contained
# win-x64: .NET is included, nothing else to install), the icon, Install.ps1 and the Windows test script. Runs on Windows (Git Bash/WSL), Linux or macOS.
#   scripts/build-windows-package.sh [output-dir]
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:-$repo/out/package}"
stage="$out/XTouchMiddleware-win-x64"
rm -rf "$stage" && mkdir -p "$stage"
dotnet publish "$repo/src/XTouch.Service" -c Release -r win-x64 --self-contained -o "$stage/service" --nologo -p:DebugType=none
dotnet publish "$repo/src/XTouch.UI" -c Release -r win-x64 --self-contained -o "$stage/ui" --nologo -p:DebugType=none
cp "$repo/src/XTouch.UI/Assets/xtouch.ico" "$stage/xtouch.ico"
cp "$repo/scripts/Install-Package.ps1" "$stage/Install.ps1"
cp "$repo/scripts/Test-OnWindows.ps1" "$stage/Test-OnWindows.ps1"
# Double-click launchers: Windows blocks unsigned scripts that came from a download (execution policy),
# so run them with -ExecutionPolicy Bypass for this one process only. Nothing on the PC is changed.
printf '@echo off\r\nrem Installs X-Touch Middleware. Double-click me.\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File "%%~dp0Install.ps1" %%*\r\necho.\r\npause\r\n' > "$stage/Install.cmd"
printf '@echo off\r\nrem Checks MIDI ports and the running X-Touch Middleware. Double-click me.\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File "%%~dp0Test-OnWindows.ps1" -SkipTests %%*\r\necho.\r\npause\r\n' > "$stage/Test-OnWindows.cmd"
printf 'X-Touch Middleware for Windows\r\n\r\n1. Unzip this folder.\r\n2. Double-click Install.cmd.\r\n3. Open "X-Touch Middleware" from the desktop.\r\n\r\nNothing else to install: .NET is included.\r\nDouble-click Test-OnWindows.cmd to check the MIDI ports and the running service.\r\n\r\nWhy .cmd files: Windows will not run downloaded PowerShell scripts that are not digitally signed.\r\nThe .cmd files run them with -ExecutionPolicy Bypass for that one run only; your PC settings are not changed.\r\n' > "$stage/README.txt"
(cd "$out" && rm -f XTouchMiddleware-win-x64.zip && zip -qr XTouchMiddleware-win-x64.zip XTouchMiddleware-win-x64)
echo "$out/XTouchMiddleware-win-x64.zip"
