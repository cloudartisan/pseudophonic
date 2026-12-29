#Requires -Version 7
<#
.SYNOPSIS
    CI only: installs the Scream 4.0 virtual sound card as one or more fake output devices.
.DESCRIPTION
    Scream (https://github.com/duncanthrax/scream, MS-PL) provides render endpoints with
    no hardware behind them, which stand in for monitor speakers on a GitHub runner.

    The recipe follows the continuous-integration workflow of dechamps/FlexASIO:
    the catalogue shipped in Scream 4.0 is signed in a way current Windows rejects
    (duncanthrax/scream issue 215), so it is re-signed with a throwaway self-signed
    certificate which is then trusted on the runner.

    NEVER run this on a real machine: it adds a self-signed certificate to the
    machine's trusted root store. The script refuses to run outside GitHub Actions
    unless -Force is given.
.PARAMETER NoNetwork
    Sets the driver's UseIVSHMEM option. With no IVSHMEM device present (there is none
    outside a QEMU guest) the driver then discards the audio instead of sending it to
    the network. This matters with more than one instance: the network path shares one
    kernel work item between all instances (the static CSaveData::m_pWorkItem in
    Scream's savedata.cpp), which the first stream to close frees under the others,
    and the machine then stops dead.
.PARAMETER Instances
    How many Scream devices to try to create. Whether Scream tolerates more than one
    instance is not known, so the script reports how many appeared instead of assuming.
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 8)][int]$Instances = 3,
    [int]$DevConTimeoutSeconds = 75,
    [switch]$NoNetwork,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Common.ps1')

if (-not $env:GITHUB_ACTIONS -and -not $Force) {
    throw 'This script trusts a self-signed certificate machine-wide and is meant for CI runners only.'
}

function Get-ScreamDevices {
    @(Get-PnpDevice -Class MEDIA -ErrorAction SilentlyContinue |
        Where-Object { $_.FriendlyName -like '*Scream*' -or ($_.HardwareID -join ' ') -like '*Scream*' })
}

$work = Get-CiWorkDir
$scream = Get-ScreamPackage
$driverDir = Join-Path $scream 'Install\driver\x64'
$devcon = Join-Path $scream 'Install\helpers\devcon-x64.exe'
$cat = Join-Path $driverDir 'Scream.cat'
$inf = Join-Path $driverDir 'Scream.inf'

# 1. Throwaway code-signing certificate. "-extensions v3_req" yields CA:FALSE
#    without needing an OpenSSL configuration file.
$key = Join-Path $work 'ScreamCertificate.pvk'
$cer = Join-Path $work 'ScreamCertificate.cer'
$pfx = Join-Path $work 'ScreamCertificate.pfx'
Write-Host "OpenSSL: $((Get-Command openssl).Source)"
& openssl req -batch -x509 -newkey rsa -keyout $key -out $cer -nodes -extensions v3_req -days 2 -subj '/CN=Panphonic CI Scream test certificate'
if ($LASTEXITCODE -ne 0) { throw "openssl req failed with exit code $LASTEXITCODE." }
& openssl pkcs12 -export -nodes -in $cer -inkey $key -out $pfx -passout 'pass:'
if ($LASTEXITCODE -ne 0) { throw "openssl pkcs12 failed with exit code $LASTEXITCODE." }

# 2. Re-sign the driver catalogue. signtool comes with the Windows SDK on the runner.
$signtool = Get-Command signtool -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
if (-not $signtool) {
    $signtool = Get-ChildItem -Path (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin\*\x64\signtool.exe') -ErrorAction SilentlyContinue |
        Sort-Object { try { [version]$_.Directory.Parent.Name } catch { [version]'0.0' } } -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $signtool) { throw 'signtool.exe was not found (Windows SDK missing?).' }
Write-Host "signtool: $signtool"
& $signtool sign /v /fd SHA256 /f $pfx $cat
if ($LASTEXITCODE -ne 0) { throw "signtool failed with exit code $LASTEXITCODE." }

# 3. Trust the certificate. It has to be in both stores for the install to be silent.
$null = Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\Root
$null = Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher

$options = 'HKLM:\SYSTEM\CurrentControlSet\Services\Scream\Options'
if ($NoNetwork) {
    # The driver reads its options when it loads, so they have to be there first.
    $null = New-Item -Path $options -Force
    $null = New-ItemProperty -Path $options -Name UseIVSHMEM -Value 2 -PropertyType DWord -Force
}

# 4. Each "devcon install" creates one more root-enumerated device.
$before = @(Get-ScreamDevices).Count
for ($i = 1; $i -le $Instances; $i++) {
    Write-Host "::group::devcon install Scream, instance $i of $Instances"
    $result = Invoke-WithTimeout -FilePath $devcon -ArgumentList @('install', $inf, '*Scream') -TimeoutSeconds $DevConTimeoutSeconds
    Write-Host '::endgroup::'
    # devcon: 0 = success, 1 = success but restart needed, 2 = failure.
    if ($result.TimedOut -or $result.ExitCode -notin 0, 1) {
        Write-Warning "Scream instance $i did not install (exit code $($result.ExitCode)). Not trying further instances."
        break
    }
}

if ($NoNetwork) {
    $value = (Get-ItemProperty -Path $options -ErrorAction SilentlyContinue).UseIVSHMEM
    Write-Host "Scream option UseIVSHMEM after the install: '$value'"
    if ($value -ne 2) { throw 'The UseIVSHMEM option did not survive the driver install.' }
}

Restart-AudioServices

$devices = @(Get-ScreamDevices)
$devices | Format-Table -AutoSize Status, FriendlyName, InstanceId | Out-String | Write-Host
$added = $devices.Count - $before
$healthy = @($devices | Where-Object Status -eq 'OK').Count
Add-StepSummary "### Scream virtual output devices`n`nRequested $Instances, device nodes added: $added, reporting OK: $healthy.`n"
if ($env:GITHUB_OUTPUT) {
    "scream_devices=$healthy" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
}
if ($healthy -lt 1) { throw 'No working Scream device was installed.' }
