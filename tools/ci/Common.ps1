# Shared helpers for the CI scripts in this folder. Dot-source it:
#   . (Join-Path $PSScriptRoot 'Common.ps1')

Set-StrictMode -Version Latest

# Third-party downloads used only on CI runners. Each is pinned by SHA-256.
$script:ScreamZipUrl = 'https://github.com/duncanthrax/scream/releases/download/4.0/Scream4.0.zip'
$script:ScreamZipSha256 = 'fa33e25f9a46c61e4e0cd83362c51c3d2a45c6fe4091aad7507e240e40f1a520'
# Keep in step with VbCableUrl and VbCableSha256 in installer/pseudophonic.iss.
$script:VbCableZipUrl = 'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip'
$script:VbCableZipSha256 = 'bc44e8974191a5a2427d6c979e2dab08dbb09925f3f435dfa2f0ba3e45b6eb90'

function Get-CiWorkDir {
    $base = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [System.IO.Path]::GetTempPath() }
    (New-Item -ItemType Directory -Force -Path (Join-Path $base 'pseudophonic-audio-ci')).FullName
}

function Save-VerifiedDownload {
    # Downloads a file and refuses to keep it unless its SHA-256 matches.
    param(
        [Parameter(Mandatory)][string]$Uri,
        [Parameter(Mandatory)][string]$Sha256,
        [Parameter(Mandatory)][string]$OutFile
    )
    if (Test-Path -LiteralPath $OutFile) {
        if ((Get-FileHash -LiteralPath $OutFile -Algorithm SHA256).Hash -eq $Sha256) { return }
        Remove-Item -LiteralPath $OutFile -Force
    }
    Write-Host "Downloading $Uri"
    Invoke-WebRequest -Uri $Uri -OutFile $OutFile -MaximumRetryCount 3 -RetryIntervalSec 5
    $actual = (Get-FileHash -LiteralPath $OutFile -Algorithm SHA256).Hash
    if ($actual -ne $Sha256) {
        Remove-Item -LiteralPath $OutFile -Force
        throw "SHA-256 mismatch for $Uri. Expected $Sha256 but got $($actual.ToLowerInvariant()). The upstream file has changed: inspect it before updating the pin."
    }
    Write-Host "Verified SHA-256 of $(Split-Path -Leaf $OutFile)"
}

function Get-ScreamPackage {
    # Downloads and unpacks Scream 4.0 once and returns the folder that contains "Install".
    # The package also provides devcon-x64.exe, which the VB-CABLE script reuses.
    $work = Get-CiWorkDir
    $dir = Join-Path $work 'Scream'
    if (-not (Test-Path -LiteralPath (Join-Path $dir 'Install\helpers\devcon-x64.exe'))) {
        $zip = Join-Path $work 'Scream4.0.zip'
        Save-VerifiedDownload -Uri $script:ScreamZipUrl -Sha256 $script:ScreamZipSha256 -OutFile $zip
        Expand-Archive -LiteralPath $zip -DestinationPath $dir -Force
    }
    $dir
}

function Invoke-WithTimeout {
    # Runs a program, echoes its output, and kills it if it runs too long. Driver
    # installs can block for ever on a prompt nobody can see on a CI runner.
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$ArgumentList = @(),
        [int]$TimeoutSeconds = 120,
        [string]$WorkingDirectory
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new($FilePath)
    foreach ($argument in $ArgumentList) { $psi.ArgumentList.Add($argument) }
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    if ($WorkingDirectory) { $psi.WorkingDirectory = $WorkingDirectory }

    Write-Host "> $FilePath $($ArgumentList -join ' ')"
    $process = [System.Diagnostics.Process]::Start($psi)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $timedOut = -not $process.WaitForExit($TimeoutSeconds * 1000)
    if ($timedOut) {
        Write-Warning "Timed out after $TimeoutSeconds s, killing the process tree."
        try { $process.Kill($true) } catch { Write-Warning "Kill failed: $_" }
        $null = $process.WaitForExit(10000)
    }
    else {
        # Lets the asynchronous readers drain.
        $process.WaitForExit()
    }

    $output = ''
    if ($stdout.Wait(10000)) { $output += $stdout.Result }
    if ($stderr.Wait(10000)) { $output += $stderr.Result }
    if ($output.Trim()) { Write-Host $output.TrimEnd() }
    $exitCode = if ($timedOut) { -1 } else { $process.ExitCode }
    Write-Host "  exit code: $exitCode"
    [pscustomobject]@{ ExitCode = $exitCode; TimedOut = $timedOut; Output = $output }
}

function Add-StepSummary {
    # Appends Markdown to the GitHub job summary and echoes it to the log.
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Markdown)
    Write-Host $Markdown
    if ($env:GITHUB_STEP_SUMMARY) {
        $Markdown | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
    }
}

function Restart-AudioServices {
    # New endpoints show up sooner after a restart. On windows-2022 and later
    # images the audio service is not running by default at all.
    foreach ($name in 'AudioEndpointBuilder', 'AudioSrv') {
        try {
            Restart-Service -Name $name -Force -ErrorAction Stop
        }
        catch {
            Write-Warning "Could not restart ${name}: $_"
        }
    }
    foreach ($name in 'AudioEndpointBuilder', 'AudioSrv') {
        try {
            Start-Service -Name $name -ErrorAction Stop
        }
        catch {
            Write-Warning "Could not start ${name}: $_"
        }
    }
    Get-Service -Name AudioEndpointBuilder, AudioSrv | Format-Table -AutoSize Name, Status, StartType | Out-String | Write-Host
}
