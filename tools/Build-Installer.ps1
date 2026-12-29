#Requires -Version 7
<#
.SYNOPSIS
    Compiles installer/pseudophonic.iss into Pseudophonic-Setup-<version>.exe with Inno Setup.
.DESCRIPTION
    Used by CI and the release workflow, and works the same on a developer's Windows
    machine. Publish the application first (see .github/workflows/ci.yml for the command).
.PARAMETER Version
    Version to stamp into the installer. Defaults to <Version> in Directory.Build.props.
.PARAMETER PublishDir
    Folder holding the published application (must contain Pseudophonic.exe).
.PARAMETER OutputDir
    Folder that receives the installer.
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$PublishDir,
    [string]$OutputDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $PublishDir) { $PublishDir = Join-Path $repoRoot 'artifacts/publish' }
if (-not $OutputDir) { $OutputDir = Join-Path $repoRoot 'artifacts/installer' }

if (-not $Version) {
    [xml]$props = Get-Content -LiteralPath (Join-Path $repoRoot 'Directory.Build.props') -Raw
    $node = $props.SelectSingleNode('/Project/PropertyGroup/Version')
    if (-not $node) { throw 'No -Version given and no <Version> found in Directory.Build.props.' }
    $Version = $node.InnerText.Trim()
}
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Version '$Version' is not of the form 1.2.3 or 1.2.3-suffix."
}

$PublishDir = (Resolve-Path -LiteralPath $PublishDir).Path
if (-not (Test-Path -LiteralPath (Join-Path $PublishDir 'Pseudophonic.exe'))) {
    throw "Pseudophonic.exe was not found in '$PublishDir'. Publish the application first."
}
$OutputDir = (New-Item -ItemType Directory -Force -Path $OutputDir).FullName

# GitHub's Windows runners ship Inno Setup. It is usually on PATH, but look in
# the default install folders too.
$iscc = Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
if (-not $iscc) {
    $iscc = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $iscc) { throw 'ISCC.exe (Inno Setup 6) was not found. Install it from https://jrsoftware.org/isdl.php.' }
Write-Host "Using $iscc"

$script = Join-Path $repoRoot 'installer/pseudophonic.iss'
& $iscc "/DAppVersion=$Version" "/DPublishDir=$PublishDir" "/DOutputDir=$OutputDir" $script
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE." }

$installer = Join-Path $OutputDir "Pseudophonic-Setup-$Version.exe"
if (-not (Test-Path -LiteralPath $installer)) { throw "Expected installer '$installer' was not produced." }
Write-Host "Built $installer ($([math]::Round((Get-Item -LiteralPath $installer).Length / 1MB, 1)) MB)"

if ($env:GITHUB_OUTPUT) {
    "installer=$installer" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    "version=$Version" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
}
