<#
.SYNOPSIS
    Installs a pre-built X-Touch Middleware package on this PC and puts the "X-Touch Middleware" shortcut
    (golden-yellow icon) on the desktop. No source code or build tools needed; needs the .NET 10 runtimes
    (included with the .NET 10 SDK, or install "ASP.NET Core Runtime 10" and ".NET Desktop Runtime 10").

.EXAMPLE
    Double-click Install.cmd (it runs this script past Windows' block on downloaded scripts), or:
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\XTouchMiddleware'),
    [string]$ShortcutName = 'X-Touch Middleware'
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot

$runtimes = & dotnet --list-runtimes 2>$null
if (-not ($runtimes -match '^Microsoft\.AspNetCore\.App 10\.') -or -not ($runtimes -match '^Microsoft\.NETCore\.App 10\.')) {
    throw 'The .NET 10 runtimes were not found. Install the .NET 10 SDK, or the ASP.NET Core Runtime 10 and .NET Desktop Runtime 10, from https://dotnet.microsoft.com/download and run this again.'
}

# Stop a running copy so its files can be replaced (the UI starts the service again).
Get-Process -Name 'XTouch.Service', 'XTouch.UI' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) } |
    ForEach-Object { Write-Host "Stopping $($_.Name)"; $_ | Stop-Process -Force; $_.WaitForExit(5000) | Out-Null }

foreach ($part in 'service', 'ui') {
    $target = Join-Path $InstallDir $part
    New-Item -ItemType Directory -Force -Path $target | Out-Null
    # Copy everything except settings you may have changed (appsettings.Local.json, profiles, logs are kept).
    robocopy (Join-Path $here $part) $target /E /NFL /NDL /NJH /NJS /NP /XF appsettings.Local.json /XD profiles logs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying $part failed (robocopy exit $LASTEXITCODE)." }
}
Copy-Item (Join-Path $here 'xtouch.ico') (Join-Path $InstallDir 'xtouch.ico') -Force

# Files from a downloaded zip carry Windows' "came from the internet" mark, which makes SmartScreen warn when the
# app starts. They are now installed on purpose, so remove that mark from the installed copies.
Get-ChildItem $InstallDir -Recurse -File | Unblock-File

$desktop = [Environment]::GetFolderPath('Desktop')
$lnkPath = Join-Path $desktop "$ShortcutName.lnk"
$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut($lnkPath)
$lnk.TargetPath = Join-Path $InstallDir 'ui\XTouch.UI.exe'
$lnk.WorkingDirectory = Join-Path $InstallDir 'ui'
$lnk.IconLocation = (Join-Path $InstallDir 'xtouch.ico') + ',0'
$lnk.Description = 'Behringer X-Touch middleware'
$lnk.Save()

Write-Host ''
Write-Host "Installed to:     $InstallDir" -ForegroundColor Green
Write-Host "Shortcut created: $lnkPath" -ForegroundColor Green
Write-Host "Settings:         $(Join-Path $InstallDir 'service\appsettings.Local.json') (create it to set the X32 address, DAW connection, ...)"
