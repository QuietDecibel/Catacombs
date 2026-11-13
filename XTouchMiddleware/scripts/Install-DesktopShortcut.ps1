<#
.SYNOPSIS
    Builds X-Touch Middleware and puts an "X-Touch Middleware" shortcut (golden-yellow icon) on your desktop.

.DESCRIPTION
    1. Publishes XTouch.Service and XTouch.UI into -InstallDir (service\ and ui\ subfolders).
       Existing settings (appsettings.Local.json) and profiles in the install folder are kept.
    2. Copies the icon and creates "X-Touch Middleware.lnk" on the desktop pointing at the UI.
       The UI starts the service automatically if it is not already running.

    3. If the Windows MIDI Services SDK package (Windows.Devices.Midi2) is available, also builds the plug-in that
       lets the service create its own "X-Touch Middleware" MIDI device and its own loopback ports (no loopMIDI).
       The package is found in your NuGet cache (any app built with the SDK put it there) or as a .nupkg in
       XTouchMiddleware\packages\ (download it from https://aka.ms/midireleases).

    Requires the .NET 10 SDK (https://dotnet.microsoft.com/download) to build.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\Install-DesktopShortcut.ps1

.EXAMPLE
    # Make the service appear to DAWs as its own MIDI device "X-Touch Middleware" (Windows MIDI Services)
    .\scripts\Install-DesktopShortcut.ps1 -DawConnection Device

.EXAMPLE
    # Only (re)create the shortcut for an existing install
    .\scripts\Install-DesktopShortcut.ps1 -SkipPublish
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\XTouchMiddleware'),
    [string]$Runtime = 'win-x64',
    [string]$ShortcutName = 'X-Touch Middleware',
    [switch]$SkipPublish,

    # Device = the service hosts the "X-Touch Middleware" MIDI device (Windows MIDI Services).
    # Ports  = the DAW uses the XTM Surface / XTM Feedback ports. Keep = leave the current setting.
    [ValidateSet('Keep', 'Device', 'Ports')]
    [string]$DawConnection = 'Keep',

    # Windows.Devices.Midi2 package version; default: the newest one found.
    [string]$MidiSdkVersion
)

function Find-MidiSdkVersion([string]$repoDir) {
    $versions = @()
    $cacheRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
    $cache = Join-Path $cacheRoot 'windows.devices.midi2'
    if (Test-Path $cache) { $versions += Get-ChildItem $cache -Directory | ForEach-Object Name }
    $local = Join-Path $repoDir 'packages'
    if (Test-Path $local) {
        $versions += Get-ChildItem $local -Filter 'Windows.Devices.Midi2.*.nupkg' |
            ForEach-Object { $_.BaseName.Substring('Windows.Devices.Midi2.'.Length) }
    }
    # Newest first: compare the numeric part, then the pre-release label.
    $versions | Sort-Object -Unique -Descending -Property @{ Expression = { [version](($_ -split '-')[0]) } }, @{ Expression = { $_ } } |
        Select-Object -First 1
}

function Set-DawTransport([string]$settingsFile, [string]$transport) {
    $json = if (Test-Path $settingsFile) { Get-Content $settingsFile -Raw | ConvertFrom-Json } else { [pscustomobject]@{} }
    if (-not $json.PSObject.Properties['Targets']) { $json | Add-Member Targets ([pscustomobject]@{}) }
    if (-not $json.Targets.PSObject.Properties['Daw']) { $json.Targets | Add-Member Daw ([pscustomobject]@{}) }
    if ($json.Targets.Daw.PSObject.Properties['Transport']) { $json.Targets.Daw.Transport = $transport }
    else { $json.Targets.Daw | Add-Member Transport $transport }
    $json | ConvertTo-Json -Depth 10 | Set-Content $settingsFile -Encoding UTF8
}

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot                     # ...\XTouchMiddleware
$serviceDir = Join-Path $InstallDir 'service'
$uiDir = Join-Path $InstallDir 'ui'
$uiExe = Join-Path $uiDir 'XTouch.UI.exe'
$iconSource = Join-Path $repo 'src\XTouch.UI\Assets\xtouch.ico'
$iconTarget = Join-Path $InstallDir 'xtouch.ico'

if (-not $SkipPublish) {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'The .NET SDK was not found. Install the .NET 10 SDK from https://dotnet.microsoft.com/download and run this script again.'
    }

    # A running service locks its files; stop it so it can be updated (the UI restarts it).
    Get-Process -Name 'XTouch.Service', 'XTouch.UI' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) } |
        ForEach-Object { Write-Host "Stopping $($_.Name) (pid $($_.Id))"; $_ | Stop-Process -Force; $_.WaitForExit(5000) | Out-Null }

    Write-Host "Publishing service to $serviceDir ..."
    dotnet publish (Join-Path $repo 'src\XTouch.Service') -c Release -r $Runtime --self-contained -o $serviceDir --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publishing XTouch.Service failed.' }

    Write-Host "Publishing UI to $uiDir ..."
    dotnet publish (Join-Path $repo 'src\XTouch.UI') -c Release -r $Runtime --self-contained -o $uiDir --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publishing XTouch.UI failed.' }

    # Optional Windows MIDI Services plug-in (own MIDI device + loopback ports without loopMIDI).
    if (-not $MidiSdkVersion) { $MidiSdkVersion = Find-MidiSdkVersion $repo }
    if ($MidiSdkVersion) {
        Write-Host "Building the Windows MIDI Services plug-in (Windows.Devices.Midi2 $MidiSdkVersion) ..."
        dotnet publish (Join-Path $repo 'src\XTouch.Daw.WindowsMidiServices') -c Release -r $Runtime --no-self-contained `
            -o $serviceDir -p:MidiSdkVersion=$MidiSdkVersion --nologo
        if ($LASTEXITCODE -ne 0) {
            Write-Warning 'Building the Windows MIDI Services plug-in failed; the DAW link will use the XTM Surface / XTM Feedback ports.'
            $pluginBuilt = $false
        } else { $pluginBuilt = $true }
    } else {
        Write-Host 'Windows MIDI Services SDK package not found: skipping the plug-in (see the script help to add it).'
        $pluginBuilt = $false
    }
}

if ($DawConnection -ne 'Keep') {
    if ($DawConnection -eq 'Device' -and -not (Test-Path (Join-Path $serviceDir 'XTouch.Daw.WindowsMidiServices.dll'))) {
        throw 'The Windows MIDI Services plug-in is not installed, so the service cannot create its own MIDI device. Put Windows.Devices.Midi2.<version>.nupkg in XTouchMiddleware\packages and run this script again.'
    }
    $transport = if ($DawConnection -eq 'Device') { 'WindowsMidiServices' } else { 'Midi' }
    Set-DawTransport (Join-Path $serviceDir 'appsettings.Local.json') $transport
    Write-Host "DAW connection set to $DawConnection ($transport)."
}

if (-not (Test-Path $uiExe)) {
    throw "XTouch.UI.exe not found in $uiDir. Run the script without -SkipPublish first."
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item $iconSource $iconTarget -Force

$desktop = [Environment]::GetFolderPath('Desktop')            # also correct when the desktop is redirected to OneDrive
$lnkPath = Join-Path $desktop "$ShortcutName.lnk"

$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut($lnkPath)
$lnk.TargetPath = $uiExe
$lnk.WorkingDirectory = $uiDir
$lnk.IconLocation = "$iconTarget,0"
$lnk.Description = 'Behringer X-Touch middleware - control surface for the X32'
$lnk.Save()

Write-Host ''
Write-Host "Shortcut created: $lnkPath" -ForegroundColor Green
Write-Host "Installed to:     $InstallDir"
Write-Host "Service settings: $(Join-Path $serviceDir 'appsettings.Local.json') (create it to set the X32 address; see README)"
