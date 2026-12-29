#Requires -Version 7
<#
.SYNOPSIS
    Waits for audio endpoints to appear, lists them, and writes the list to the job summary.
.DESCRIPTION
    Endpoints can show up well after the driver install returns, so this polls. On
    failure it dumps everything known about audio devices and services to the log.
#>
[CmdletBinding()]
param(
    [int]$MinRender = 1,
    [int]$MinCapture = 0,
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Common.ps1')

function Get-Endpoints {
    # MMDevice endpoint instance ids look like SWD\MMDEVAPI\{0.0.0.00000000}.{guid}
    # for render and {0.0.1.00000000}.{guid} for capture.
    @(Get-PnpDevice -Class AudioEndpoint -PresentOnly -ErrorAction SilentlyContinue | ForEach-Object {
            $flow = if ($_.InstanceId -like '*{0.0.0.*') { 'render' } elseif ($_.InstanceId -like '*{0.0.1.*') { 'capture' } else { 'unknown' }
            [pscustomobject]@{ Flow = $flow; Name = $_.FriendlyName; Status = $_.Status; InstanceId = $_.InstanceId }
        })
}

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
do {
    $endpoints = Get-Endpoints
    $render = @($endpoints | Where-Object { $_.Flow -eq 'render' -and $_.Status -eq 'OK' })
    $capture = @($endpoints | Where-Object { $_.Flow -eq 'capture' -and $_.Status -eq 'OK' })
    $enough = ($render.Count -ge $MinRender) -and ($capture.Count -ge $MinCapture)
    if (-not $enough) {
        Write-Host "Waiting for endpoints: $($render.Count) render, $($capture.Count) capture so far."
        Start-Sleep -Seconds 3
    }
} while (-not $enough -and (Get-Date) -lt $deadline)

if ($enough) {
    # Give stragglers (further Scream instances, for example) a moment to arrive too.
    Start-Sleep -Seconds 5
    $endpoints = Get-Endpoints
    $render = @($endpoints | Where-Object { $_.Flow -eq 'render' -and $_.Status -eq 'OK' })
    $capture = @($endpoints | Where-Object { $_.Flow -eq 'capture' -and $_.Status -eq 'OK' })
}

$lines = @(
    '### Audio endpoints (Plug and Play view)',
    '',
    "Render: $($render.Count), capture: $($capture.Count) (needed at least $MinRender and $MinCapture).",
    '',
    '| Flow | Name | Status |',
    '| --- | --- | --- |'
)
foreach ($endpoint in ($endpoints | Sort-Object Flow, Name)) {
    $lines += "| $($endpoint.Flow) | $($endpoint.Name) | $($endpoint.Status) |"
}
Add-StepSummary (($lines -join "`n") + "`n")

if ($env:GITHUB_OUTPUT) {
    "render_endpoints=$($render.Count)" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    "capture_endpoints=$($capture.Count)" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
}

if (-not $enough) {
    Write-Host '::group::Diagnostics: every AudioEndpoint device'
    Get-PnpDevice -Class AudioEndpoint -ErrorAction SilentlyContinue | Format-Table -AutoSize Status, Present, FriendlyName, InstanceId | Out-String -Width 250 | Write-Host
    Write-Host '::endgroup::'
    Write-Host '::group::Diagnostics: every MEDIA device'
    Get-PnpDevice -Class MEDIA -ErrorAction SilentlyContinue | Format-Table -AutoSize Status, Present, FriendlyName, InstanceId | Out-String -Width 250 | Write-Host
    Write-Host '::endgroup::'
    Write-Host '::group::Diagnostics: audio services'
    Get-Service -Name AudioSrv, AudioEndpointBuilder | Format-List Name, Status, StartType | Out-String | Write-Host
    Write-Host '::endgroup::'
    throw "Only $($render.Count) render and $($capture.Count) capture endpoints appeared within $TimeoutSeconds s."
}
