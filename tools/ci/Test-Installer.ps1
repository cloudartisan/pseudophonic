#Requires -Version 7
<#
.SYNOPSIS
    Smoke-tests a Pseudophonic installer: silent install, checks, silent uninstall.
.DESCRIPTION
    Needs an elevated session (GitHub's Windows runners are elevated). VB-CABLE is
    skipped with /SKIPVBCABLE, so no driver is touched.
.PARAMETER InstallerPath
    The Pseudophonic-Setup-<version>.exe to test.
.PARAMETER ExpectedVersion
    Version the installed application must carry. Defaults to the version in the
    installer's file name.
.PARAMETER RequireVersionOutput
    Fail if "Pseudophonic.exe --version" prints nothing. The workflows pass it. With
    the switch off, an empty answer is only a warning, but a wrong answer always fails.
.PARAMETER LogDir
    Where the Inno Setup install and uninstall logs are written.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [string]$ExpectedVersion,
    [switch]$RequireVersionOutput,
    [string]$LogDir
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Common.ps1')

$InstallerPath = (Resolve-Path -LiteralPath $InstallerPath).Path
if (-not $ExpectedVersion) {
    if ((Split-Path -Leaf $InstallerPath) -match '^Pseudophonic-Setup-(.+)\.exe$') { $ExpectedVersion = $Matches[1] }
    else { throw 'Cannot work out the expected version from the installer file name. Pass -ExpectedVersion.' }
}
if (-not $LogDir) { $LogDir = Join-Path (Split-Path -Parent $InstallerPath) 'logs' }
$LogDir = (New-Item -ItemType Directory -Force -Path $LogDir).FullName

$installDir = Join-Path $env:ProgramFiles 'Pseudophonic'
$exe = Join-Path $installDir 'Pseudophonic.exe'
$uninstaller = Join-Path $installDir 'unins000.exe'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Pseudophonic.lnk'
# AppId from installer/pseudophonic.iss, with the "_is1" suffix Inno Setup appends.
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{C9070AC4-AE02-4E05-812A-9D5E7C560086}_is1'
$silent = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
$failures = [System.Collections.Generic.List[string]]::new()

function Assert-That {
    param([bool]$Condition, [string]$Message)
    if ($Condition) { Write-Host "  ok: $Message" }
    else {
        Write-Host "::error::Smoke test: $Message"
        $failures.Add($Message)
    }
}

function Get-RegistryValue {
    # Returns $null when the key or the value does not exist.
    param([string]$Path, [string]$Name)
    $item = Get-ItemProperty -LiteralPath $Path -ErrorAction SilentlyContinue
    if ($item -and $item.PSObject.Properties[$Name]) { $item.$Name }
}

Write-Host "Installer: $InstallerPath"
Write-Host "Expected version: $ExpectedVersion"

Write-Host '::group::Silent install'
$install = Invoke-WithTimeout -FilePath $InstallerPath -TimeoutSeconds 300 `
    -ArgumentList ($silent + @('/SKIPVBCABLE', "/LOG=$(Join-Path $LogDir 'install.log')"))
Write-Host '::endgroup::'
if ($install.TimedOut -or $install.ExitCode -ne 0) {
    throw "Silent install failed (exit code $($install.ExitCode)). See install.log in the uploaded logs."
}

Write-Host 'Checking the installation'
Assert-That (Test-Path -LiteralPath $exe) "Pseudophonic.exe exists at $exe"
Assert-That (Test-Path -LiteralPath $uninstaller) 'the uninstaller exists'
Assert-That (Test-Path -LiteralPath $shortcut) 'the Start menu shortcut exists'
$displayVersion = Get-RegistryValue -Path $uninstallKey -Name 'DisplayVersion'
Assert-That ($displayVersion -eq $ExpectedVersion) "the uninstall entry reports version $ExpectedVersion (found '$displayVersion')"
$runValue = Get-RegistryValue -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'Pseudophonic'
# The "Start Pseudophonic when I sign in" task is ticked by default.
Assert-That ($runValue -eq "`"$exe`" --tray") "the autostart entry starts the installed executable with --tray (found '$runValue')"

if (Test-Path -LiteralPath $exe) {
    # The build stamps the version into the executable's resources.
    $productVersion = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
    Assert-That ("$productVersion".StartsWith($ExpectedVersion)) "the executable's product version starts with $ExpectedVersion (found '$productVersion')"

    Write-Host '::group::Pseudophonic.exe --version'
    $run = Invoke-WithTimeout -FilePath $exe -ArgumentList @('--version') -TimeoutSeconds 30
    Write-Host '::endgroup::'
    $printed = $run.Output.Trim()
    if ($run.TimedOut) {
        Assert-That $false '"Pseudophonic.exe --version" exits within 30 seconds'
    }
    elseif (-not $printed) {
        if ($RequireVersionOutput) {
            Assert-That $false '"Pseudophonic.exe --version" prints the version'
        }
        else {
            Write-Host '::warning::Pseudophonic.exe --version printed nothing. Pass -RequireVersionOutput to Test-Installer.ps1 to make this a failure.'
        }
    }
    else {
        Assert-That ($run.ExitCode -eq 0) "`"Pseudophonic.exe --version`" exits with code 0 (got $($run.ExitCode))"
        Assert-That ($printed.Contains($ExpectedVersion)) "`"Pseudophonic.exe --version`" mentions $ExpectedVersion (printed '$printed')"
    }
}

if (Test-Path -LiteralPath $uninstaller) {
    Write-Host '::group::Silent uninstall'
    $uninstall = Invoke-WithTimeout -FilePath $uninstaller -TimeoutSeconds 180 `
        -ArgumentList ($silent + @("/LOG=$(Join-Path $LogDir 'uninstall.log')"))
    Write-Host '::endgroup::'
    Assert-That ((-not $uninstall.TimedOut) -and $uninstall.ExitCode -eq 0) "silent uninstall exits with code 0 (got $($uninstall.ExitCode))"

    # The uninstaller finishes its work from a temporary copy, so allow it a moment.
    $deadline = (Get-Date).AddSeconds(30)
    while ((Test-Path -LiteralPath $exe) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 1 }
    Assert-That (-not (Test-Path -LiteralPath $exe)) 'Pseudophonic.exe is gone after uninstall'
    Assert-That (-not (Test-Path -LiteralPath $shortcut)) 'the Start menu shortcut is gone after uninstall'
    Assert-That (-not (Test-Path -LiteralPath $uninstallKey)) 'the uninstall entry is gone after uninstall'
    $runValue = Get-RegistryValue -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'Pseudophonic'
    Assert-That ([string]::IsNullOrEmpty($runValue)) 'the autostart entry is gone after uninstall'
}

if ($failures.Count -gt 0) {
    throw "Installer smoke test failed:`n - $($failures -join "`n - ")"
}
Write-Host 'Installer smoke test passed.'
