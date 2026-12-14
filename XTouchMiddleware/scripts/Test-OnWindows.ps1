<#
.SYNOPSIS
    Runs every check for X-Touch Middleware that needs a Windows PC, and prints a PASS / FAIL / WARN summary.

.DESCRIPTION
    1. All automated tests (the same suite CI runs).
    2. The Windows MIDI Services plug-in builds (when the Windows.Devices.Midi2 package is on this PC).
    3. MIDI ports, read with Windows' own MIDI API: the X-Touch, and XTM Surface / XTM Feedback for DAWs.
    4. If the installed service is running: what it is connected to (X-Touch, DAW, mixer) and its setup hints.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\Test-OnWindows.ps1
#>
[CmdletBinding()]
param(
    [string]$ServiceUrl = 'http://127.0.0.1:5280',
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$results = [ordered]@{}

function Step([string]$name, [scriptblock]$body) {
    Write-Host "`n== $name" -ForegroundColor Cyan
    try {
        $r = & $body
        $results[$name] = if ($r -is [string] -and ($r.StartsWith('WARN') -or $r.StartsWith('SKIP'))) { $r } else { 'PASS' }
    } catch {
        $results[$name] = "FAIL: $($_.Exception.Message)"
        Write-Host $_.Exception.Message -ForegroundColor Red
    }
}

function Get-WinMmPorts {
    if (-not ('WinMmPorts' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class WinMmPorts {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MIDIINCAPS { public ushort wMid, wPid; public uint vDriverVersion; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname; public uint dwSupport; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MIDIOUTCAPS { public ushort wMid, wPid; public uint vDriverVersion; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname; public ushort wTechnology, wVoices, wNotes, wChannelMask; public uint dwSupport; }
    [DllImport("winmm.dll")] static extern uint midiInGetNumDevs();
    [DllImport("winmm.dll")] static extern uint midiOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern uint midiInGetDevCapsW(UIntPtr id, ref MIDIINCAPS caps, uint size);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern uint midiOutGetDevCapsW(UIntPtr id, ref MIDIOUTCAPS caps, uint size);
    public static string[] Inputs() { var l = new List<string>(); for (uint i = 0; i < midiInGetNumDevs(); i++) { var c = new MIDIINCAPS(); if (midiInGetDevCapsW((UIntPtr)i, ref c, (uint)Marshal.SizeOf(c)) == 0) l.Add(c.szPname); } return l.ToArray(); }
    public static string[] Outputs() { var l = new List<string>(); for (uint i = 0; i < midiOutGetNumDevs(); i++) { var c = new MIDIOUTCAPS(); if (midiOutGetDevCapsW((UIntPtr)i, ref c, (uint)Marshal.SizeOf(c)) == 0) l.Add(c.szPname); } return l.ToArray(); }
}
'@
    }
    [pscustomobject]@{ Inputs = [WinMmPorts]::Inputs(); Outputs = [WinMmPorts]::Outputs() }
}


if (-not $SkipTests -and -not (Test-Path (Join-Path $repo 'XTouchMiddleware.slnx'))) { $SkipTests = $true; $results['Automated tests'] = 'SKIP: no source code here (installed package).' }
if (-not $SkipTests) {
    Step 'Automated tests' {
        dotnet test (Join-Path $repo 'XTouchMiddleware.slnx') --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet test failed (exit $LASTEXITCODE)" }
    }
}

Step 'Windows MIDI Services plug-in builds' {
    if (-not (Test-Path (Join-Path $repo 'src\XTouch.Daw.WindowsMidiServices'))) { return 'SKIP: no source code here (installed package).' }
    $cacheRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
    $found = (Test-Path (Join-Path $cacheRoot 'windows.devices.midi2')) -or
             (Get-ChildItem (Join-Path $repo 'packages') -Filter 'Windows.Devices.Midi2.*.nupkg' -ErrorAction SilentlyContinue)
    if (-not $found) { return 'SKIP: Windows.Devices.Midi2 package not on this PC (only needed for the "X-Touch Middleware" MIDI device).' }
    $versions = @()
    if (Test-Path (Join-Path $cacheRoot 'windows.devices.midi2')) { $versions += Get-ChildItem (Join-Path $cacheRoot 'windows.devices.midi2') -Directory | ForEach-Object Name }
    $versions += Get-ChildItem (Join-Path $repo 'packages') -Filter 'Windows.Devices.Midi2.*.nupkg' -ErrorAction SilentlyContinue | ForEach-Object { $_.BaseName.Substring('Windows.Devices.Midi2.'.Length) }
    $version = $versions | Sort-Object -Unique -Descending -Property @{ Expression = { [version](($_ -split '-')[0]) } }, @{ Expression = { $_ } } | Select-Object -First 1
    Write-Host "Using Windows.Devices.Midi2 $version"
    dotnet build (Join-Path $repo 'src\XTouch.Daw.WindowsMidiServices') -c Release -r win-x64 -p:MidiSdkVersion=$version --nologo
    if ($LASTEXITCODE -ne 0) { throw "plug-in build failed (exit $LASTEXITCODE). Send the errors above." }
}

Step 'MIDI ports' {
    $ports = Get-WinMmPorts
    Write-Host ("MIDI inputs:  " + ($ports.Inputs -join ', '))
    Write-Host ("MIDI outputs: " + ($ports.Outputs -join ', '))
    $missing = @()
    if (-not ($ports.Inputs | Where-Object { $_ -like '*X-TOUCH*' })) { $missing += 'X-Touch (boot it in MC mode, USB)' }
    if (-not ($ports.Inputs | Where-Object { $_ -like '*XTM Surface*' })) { $missing += 'XTM Surface' }
    if (-not ($ports.Outputs | Where-Object { $_ -like '*XTM Feedback*' })) { $missing += 'XTM Feedback' }
    if ($missing.Count -gt 0) { return "WARN: not found: $($missing -join ', '). DAW ports come from loopMIDI or the middleware's plug-in." }
}

Step 'Running service' {
    try { $c = Invoke-RestMethod "$ServiceUrl/api/connections" -TimeoutSec 3 }
    catch { return "SKIP: the service is not running at $ServiceUrl (open X-Touch Middleware from the desktop shortcut and run this again)." }
    $s = $c.surface
    Write-Host ("X-Touch : " + $(if ($s.connected) { "connected ($($s.port))" } else { "NOT connected - $($s.error)" }))
    foreach ($t in $c.targets) { Write-Host ("Target  : {0} {1}" -f $t.displayName, $(if ($t.connected) { '(online)' } else { '(offline)' })) }
    $d = $c.daw
    Write-Host ("DAW     : " + $(if ($d.linkActive) { "linked to $($d.activeDaw)" } else { 'not linked' }) + " via $($d.toDawPort) / $($d.fromDawPort), ports " + $(if ($d.portsOpen) { 'open' } else { 'not open' }))
    if ($d.hint) { Write-Host "Hint    : $($d.hint)" -ForegroundColor Yellow }
    Write-Host "Mode    : $($c.mode), profile $($c.activeProfile)"
    if (-not $s.connected) { return "WARN: the X-Touch is not connected: $($s.error)" }
}

Write-Host "`n== Summary" -ForegroundColor Cyan
$failed = $false
foreach ($k in $results.Keys) {
    $v = $results[$k]
    $color = if ($v -eq 'PASS') { 'Green' } elseif ($v.StartsWith('WARN') -or $v.StartsWith('SKIP')) { 'Yellow' } else { $failed = $true; 'Red' }
    Write-Host ("{0,-40} {1}" -f $k, $v) -ForegroundColor $color
}
if ($failed) { exit 1 }
