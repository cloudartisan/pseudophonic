#Requires -Version 7
<#
.SYNOPSIS
    CI only: checks that the names the installer uses to detect VB-CABLE exist on a
    machine where VB-CABLE is installed.
.DESCRIPTION
    installer/pseudophonic.iss decides whether VB-CABLE is present from two registry
    traces: the driver's service key and the uninstall entry written by VB-Audio's
    setup program. Run this after Install-VBCable.ps1.

    The service name is read out of the installer script, so the two cannot drift
    apart, and its key must exist: that fails the step when it does not. CI installs
    the driver with devcon and never runs VB-Audio's setup program, so the uninstall
    entry is not expected on a runner. Its presence or absence is only reported.
#>
[CmdletBinding()]
param(
    [string]$InstallerScript = (Join-Path $PSScriptRoot '..\..\installer\pseudophonic.iss')
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Common.ps1')

$source = Get-Content -LiteralPath $InstallerScript -Raw
if ($source -notmatch "RegKeyExists\(HKLM, 'SYSTEM\\CurrentControlSet\\Services\\([^']+)'\)") {
    throw "Could not find the VB-CABLE service name in $InstallerScript."
}
$serviceName = $Matches[1]
if ($source -notmatch "Pos\('([^']+)', Uppercase\(Names\[I\]\)\)") {
    throw "Could not find the VB-CABLE uninstall entry prefix in $InstallerScript."
}
$uninstallPrefix = $Matches[1]

# What the driver that is actually installed calls its service.
$devices = @(Get-PnpDevice -Class MEDIA -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains 'VBAudioVACWDM' })
$actualServices = @($devices | ForEach-Object { $_.Service } | Where-Object { $_ } | Sort-Object -Unique)

$serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
$serviceFound = Test-Path -LiteralPath $serviceKey

$uninstallRoots = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'
)
$uninstallEntries = @(
    foreach ($root in $uninstallRoots) {
        Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue |
            Where-Object { $_.PSChildName.ToUpperInvariant().StartsWith($uninstallPrefix) } |
            ForEach-Object { $_.Name }
    }
)
$vbAudioEntries = @(
    foreach ($root in $uninstallRoots) {
        Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue |
            Where-Object { $_.PSChildName -match 'VB' -and $_.PSChildName -match 'CABLE' } |
            ForEach-Object { $_.Name }
    }
)

$lines = @(
    '### VB-CABLE detection names',
    '',
    "| Trace the installer looks for | On this runner |",
    "| --- | --- |",
    "| Service key ``$serviceName`` | $(if ($serviceFound) { 'present' } else { '**MISSING**' }) |",
    "| Service of the installed device | $(if ($actualServices) { $actualServices -join ', ' } else { 'none found' }) |",
    "| Uninstall entry starting ``$uninstallPrefix`` | $(if ($uninstallEntries) { $uninstallEntries -join ', ' } else { 'not present (expected: devcon does not run the setup program)' }) |",
    "| Any VB-CABLE uninstall entry | $(if ($vbAudioEntries) { $vbAudioEntries -join ', ' } else { 'none' }) |",
    ''
)
Add-StepSummary ($lines -join "`n")

if (-not $serviceFound) {
    throw "The installer looks for the service '$serviceName', which does not exist on this runner. The installed device uses: $($actualServices -join ', ')."
}
if ($actualServices -and ($actualServices -notcontains $serviceName)) {
    throw "The installed VB-CABLE device uses the service '$($actualServices -join ', ')', not '$serviceName' as the installer assumes."
}
Write-Host 'The VB-CABLE service name used by the installer matches this runner.'
