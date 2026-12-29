#Requires -Version 7
<#
.SYNOPSIS
    Temporary CI experiment: does the VBAudioCableWDM_LoopBack registry value decide
    whether a loopback capture of VB-CABLE hears anything?
.DESCRIPTION
    Plays a tone into VB-CABLE and captures it by loopback four times: with the
    value as installed (1), with the value deleted, with the value set to 0, and
    with the value back at 1. Before each run after the first, the device and the
    audio services are restarted so that the driver reads the registry again.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Runner,
    [Parameter(Mandatory)][string]$OutDir
)

$ErrorActionPreference = 'Continue'
. (Join-Path $PSScriptRoot 'Common.ps1')
$key = 'HKLM\SOFTWARE\VB-Audio\Cable'
$name = 'VBAudioCableWDM_LoopBack'
$results = [System.Collections.Generic.List[object]]::new()

function Restart-Cable {
    $devices = @(Get-PnpDevice -Class MEDIA -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains 'VBAudioVACWDM' })
    foreach ($device in $devices) {
        Write-Host "Restarting $($device.InstanceId)"
        try {
            Disable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop
            Start-Sleep -Seconds 2
            Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop
        }
        catch {
            Write-Warning "Disable/enable failed: $_"
            & pnputil.exe /restart-device $device.InstanceId | Out-Host
        }
    }
    Restart-AudioServices
    Start-Sleep -Seconds 5
    Get-PnpDevice -Class MEDIA -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains 'VBAudioVACWDM' } |
        Format-Table -AutoSize Status, FriendlyName, InstanceId | Out-String | Write-Host
}

function Invoke-Trial {
    param([string]$Label)
    $query = (& reg.exe query $key /v $name 2>&1 | Out-String).Trim()
    Write-Host "::group::Trial: $Label"
    Write-Host "Registry: $query"
    $dir = Join-Path $OutDir ($Label -replace '[^a-z0-9]+', '-')
    & $Runner --out $dir --only 'volumes,cable-loopback' | Out-Host
    $code = $LASTEXITCODE
    $detail = ''
    $rowsPath = Join-Path $dir 'rows-cable-loopback.json'
    if (Test-Path -LiteralPath $rowsPath) {
        $rows = Get-Content -LiteralPath $rowsPath -Raw | ConvertFrom-Json
        $detail = ($rows | ForEach-Object { "$($_.Status): $($_.Detail)" }) -join '; '
    }
    Write-Host '::endgroup::'
    $results.Add([pscustomobject]@{ Label = $Label; ExitCode = $code; Detail = $detail })
}

Invoke-Trial 'value 1 as installed'

& reg.exe delete $key /v $name /f | Out-Host
Restart-Cable
Invoke-Trial 'value deleted'

& reg.exe add $key /v $name /t REG_DWORD /d 0 /f | Out-Host
Restart-Cable
Invoke-Trial 'value 0'

& reg.exe add $key /v $name /t REG_DWORD /d 1 /f | Out-Host
Restart-Cable
Invoke-Trial 'value 1 restored'

$lines = @('### Experiment: VB-CABLE loopback registry value', '', '| Trial | Runner exit code | Measurement |', '| --- | --- | --- |')
foreach ($r in $results) { $lines += "| $($r.Label) | $($r.ExitCode) | $($r.Detail -replace '\|', '/') |" }
Add-StepSummary (($lines -join "`n") + "`n")
exit 0
