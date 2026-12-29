#Requires -Version 7
<#
.SYNOPSIS
    CI only: installs the VB-CABLE virtual audio device with devcon, without any prompt.
.DESCRIPTION
    Adapted from windows/setup_sound.ps1 in LABSN/sound-ci-helpers
    (https://github.com/LABSN/sound-ci-helpers, commit 19599c3a177e6420c061a473b5aa63d1bc73c925),
    Copyright (c) 2019, Laboratory for Auditory Brain Science and Neuroengineering,
    BSD 3-Clause License. The full licence text is in THIRD-PARTY-NOTICES.md beside
    this script.

    Changes from the original: the download is pinned by SHA-256, devcon comes from
    the Scream package instead of a binary kept in the repository, every devcon call
    has a timeout, and the fallback publisher certificate is read from the driver's
    own signature instead of a bundled .cer file.

    VB-CABLE is donationware from VB-Audio (www.vb-cable.com). The pack is downloaded
    from VB-Audio on every run and is never stored in this repository.

    Do not use this on a real machine: end users get VB-CABLE through VB-Audio's own
    setup program, driven by the Panphonic installer.
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 8)][int]$Instances = 1,
    [int]$DevConTimeoutSeconds = 90,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Common.ps1')

if (-not $env:GITHUB_ACTIONS -and -not $Force) {
    throw 'This script is meant for CI runners only.'
}

$hardwareId = 'VBAudioVACWDM'

function Get-VbCableDevices {
    @(Get-PnpDevice -Class MEDIA -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains $hardwareId })
}

function Install-Driver {
    param([string]$Inf)
    Write-Host "Installing $Inf"
    $result = Invoke-WithTimeout -FilePath $devcon -ArgumentList @('install', $Inf, $hardwareId) -TimeoutSeconds $DevConTimeoutSeconds
    $devices = @(Get-VbCableDevices)
    $devices | Format-Table -AutoSize Status, FriendlyName, InstanceId | Out-String | Write-Host
    (-not $result.TimedOut) -and ($devices.Count -gt 0) -and -not ($devices | Where-Object Status -ne 'OK')
}

$work = Get-CiWorkDir
$devcon = Join-Path (Get-ScreamPackage) 'Install\helpers\devcon-x64.exe'
$zip = Join-Path $work 'vbcable.zip'
$dir = Join-Path $work 'vbcable'
Save-VerifiedDownload -Uri $script:VbCableZipUrl -Sha256 $script:VbCableZipSha256 -OutFile $zip
Expand-Archive -LiteralPath $zip -DestinationPath $dir -Force

# Without this value, WASAPI loopback recordings of the Windows 10 driver are silent.
& reg.exe add 'HKLM\SOFTWARE\VB-Audio\Cable' /v VBAudioCableWDM_LoopBack /t REG_DWORD /d 1 /f | Out-Host

$driver = 'win10'
# The Windows 10 driver is attestation-signed, which Windows Server may refuse to load.
if (-not (Install-Driver (Join-Path $dir 'vbMmeCable64_win10.inf'))) {
    Write-Warning 'The win10 driver did not come up. Falling back to the win7 driver.'
    $driver = 'win7'
    $null = Invoke-WithTimeout -FilePath $devcon -ArgumentList @('remove', $hardwareId) -TimeoutSeconds $DevConTimeoutSeconds

    # The win7 driver is signed with VB-Audio's own certificate, which has to be a
    # trusted publisher or Windows shows a prompt that nobody can answer on CI.
    $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $dir 'vbaudio_cable64_win7.cat')
    if ($signature.SignerCertificate) {
        Write-Host "Trusting publisher on this runner: $($signature.SignerCertificate.Subject)"
        $store = [System.Security.Cryptography.X509Certificates.X509Store]::new('TrustedPublisher', 'LocalMachine')
        $store.Open('ReadWrite')
        try { $store.Add($signature.SignerCertificate) } finally { $store.Close() }
    }
    else {
        Write-Warning "Could not read the signer certificate of the win7 catalogue (status: $($signature.Status))."
    }

    if (-not (Install-Driver (Join-Path $dir 'vbMmeCable64_win7.inf'))) {
        $driver = 'none'
        Write-Warning 'VB-CABLE device does not report OK status.'
    }
}

# Each further "devcon install" creates one more cable. Whether the driver copes with
# that is for the checks that use the extra cables to find out.
if ($driver -ne 'none') {
    $inf = Join-Path $dir ($driver -eq 'win10' ? 'vbMmeCable64_win10.inf' : 'vbMmeCable64_win7.inf')
    for ($i = 2; $i -le $Instances; $i++) {
        if (-not (Install-Driver $inf)) {
            Write-Warning "VB-CABLE instance $i did not come up. Not trying further instances."
            break
        }
    }
}

Restart-AudioServices

# GitHub's Windows Server images deny the microphone, and so every input, to the user.
& reg.exe add 'HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone' /v Value /t REG_SZ /d Allow /f | Out-Host

Add-StepSummary "### VB-CABLE`n`nDriver that came up: **$driver**.`n"
if ($env:GITHUB_OUTPUT) {
    "vbcable_driver=$driver" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
}
if ($driver -eq 'none') { throw 'VB-CABLE could not be installed.' }
