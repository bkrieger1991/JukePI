<#
.SYNOPSIS
    Builds a self-contained Windows All-in-One executable for JoniBox Manager.

.DESCRIPTION
    Packages Python, CustomTkinter, Pillow, Mutagen, SpotDL, yt-dlp, Zeroconf,
    and FFmpeg/FFprobe binaries into a single standalone Windows executable
    (dist\JoniBoxManager.exe) that runs on non-developer PCs without Python or
    FFmpeg pre-installed.
#>
[CmdletBinding()]
param(
    [switch]$OneDir,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$RepoRoot = $PSScriptRoot

function Resolve-PythonExecutable {
    $venvPython = Join-Path $RepoRoot ".venv\Scripts\python.exe"
    if (Test-Path $venvPython) {
        return $venvPython
    }
    $cmd = Get-Command python -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }
    throw "Python executable not found. Activate or create .venv first (see INSTALL.md)."
}

function Invoke-CheckedCommand {
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$FailureMessage
    )
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$FailureMessage (exit code $LASTEXITCODE)."
    }
}

$pythonExe = Resolve-PythonExecutable
Write-Host "==> Using Python: $pythonExe" -ForegroundColor Cyan

Push-Location $RepoRoot
try {
    Write-Host "==> Step 1/5: Checking PyInstaller and syntax..." -ForegroundColor Cyan
    Invoke-CheckedCommand -Executable $pythonExe -Arguments @("-m", "PyInstaller", "--version") `
        -FailureMessage "PyInstaller is not installed. Run: pip install pyinstaller"
    Invoke-CheckedCommand -Executable $pythonExe -Arguments @("-m", "compileall", "-q", "jonibox", "jonibox_manager") `
        -FailureMessage "Python syntax check failed"

    if (-not $SkipTests) {
        Write-Host "==> Step 2/5: Running automated test suite..." -ForegroundColor Cyan
        Invoke-CheckedCommand -Executable $pythonExe -Arguments @("-m", "unittest", "discover", "-s", "tests", "-v") `
            -FailureMessage "Unit/integration tests failed"
    }
    else {
        Write-Host "==> Step 2/5: Skipping test suite (-SkipTests)." -ForegroundColor Yellow
    }

    Write-Host "==> Step 3/5: Resolving FFmpeg and FFprobe binaries..." -ForegroundColor Cyan
    $ffmpegPath = (& $pythonExe -c "from jonibox_manager.spotify_importer import find_ffmpeg_executable; print(find_ffmpeg_executable() or '')").Trim()
    if (-not $ffmpegPath -or -not (Test-Path $ffmpegPath)) {
        Write-Host "    FFmpeg not found locally; downloading via spotdl --download-ffmpeg..." -ForegroundColor Yellow
        Invoke-CheckedCommand -Executable $pythonExe -Arguments @("-m", "spotdl", "--download-ffmpeg") `
            -FailureMessage "Failed to download FFmpeg via spotdl"
        $ffmpegPath = (& $pythonExe -c "from jonibox_manager.spotify_importer import find_ffmpeg_executable; print(find_ffmpeg_executable() or '')").Trim()
    }
    if (-not $ffmpegPath -or -not (Test-Path $ffmpegPath)) {
        throw "Could not locate ffmpeg.exe after fallback download."
    }

    $ffmpegDir = Split-Path -Path $ffmpegPath -Parent
    $ffprobePath = Join-Path $ffmpegDir "ffprobe.exe"
    Write-Host "    Bundling FFmpeg: $ffmpegPath" -ForegroundColor Green

    Write-Host "==> Step 4/5: Building All-in-One Windows executable with PyInstaller..." -ForegroundColor Cyan
    $modeFlag = if ($OneDir) { "--onedir" } else { "--onefile" }
    $pyInstallerArgs = [System.Collections.Generic.List[string]]::new()
    $pyInstallerArgs.AddRange([string[]]@(
        "-m", "PyInstaller",
        "--noconsole",
        $modeFlag,
        "--clean",
        "--noconfirm",
        "--name", "JoniBoxManager",
        "--paths", ".",
        "--add-binary", "${ffmpegPath};."
    ))
    if (Test-Path $ffprobePath) {
        Write-Host "    Bundling FFprobe: $ffprobePath" -ForegroundColor Green
        $pyInstallerArgs.AddRange([string[]]@("--add-binary", "${ffprobePath};."))
    }

    $collectAllPackages = @(
        "customtkinter",
        "PIL",
        "spotdl",
        "yt_dlp",
        "yt_dlp_ejs",
        "ytmusicapi",
        "pykakasi",
        "syncedlyrics",
        "SpotipyFree",
        "spotapi",
        "curl_cffi",
        "zeroconf"
    )
    foreach ($pkg in $collectAllPackages) {
        $pyInstallerArgs.AddRange([string[]]@("--collect-all", $pkg))
    }
    $pyInstallerArgs.AddRange([string[]]@(
        "--collect-data", "certifi",
        "jonibox_manager/main.py"
    ))

    Invoke-CheckedCommand -Executable $pythonExe -Arguments $pyInstallerArgs.ToArray() `
        -FailureMessage "PyInstaller build failed"

    $outputExe = if ($OneDir) {
        Join-Path $RepoRoot "dist\JoniBoxManager\JoniBoxManager.exe"
    }
    else {
        Join-Path $RepoRoot "dist\JoniBoxManager.exe"
    }
    if (-not (Test-Path $outputExe)) {
        throw "Expected output executable not found at: $outputExe"
    }

    Write-Host "==> Step 5/5: Running smoke test on $outputExe..." -ForegroundColor Cyan
    $smokeStdout = Join-Path ([System.IO.Path]::GetTempPath()) ("jonibox_smoke_{0}.txt" -f ([Guid]::NewGuid().ToString("N")))
    $smokeStderr = Join-Path ([System.IO.Path]::GetTempPath()) ("jonibox_smoke_err_{0}.txt" -f ([Guid]::NewGuid().ToString("N")))
    try {
        $proc = Start-Process -FilePath $outputExe -ArgumentList @("--internal-spotdl", "--version") `
            -Wait -PassThru -NoNewWindow `
            -RedirectStandardOutput $smokeStdout `
            -RedirectStandardError $smokeStderr
        $rawStdout = if (Test-Path $smokeStdout) { Get-Content -Path $smokeStdout -Raw } else { $null }
        $rawStderr = if (Test-Path $smokeStderr) { Get-Content -Path $smokeStderr -Raw } else { $null }
        $versionOutput = if ($null -ne $rawStdout) { $rawStdout.Trim() } else { "" }
        $errOutput = if ($null -ne $rawStderr) { $rawStderr.Trim() } else { "" }
        if ($proc.ExitCode -ne 0) {
            throw "Smoke test failed with exit code $($proc.ExitCode). Stdout: '$versionOutput' Stderr: '$errOutput'"
        }
        Write-Host "    Internal SpotDL smoke check passed (version: $versionOutput)" -ForegroundColor Green
    }
    finally {
        Remove-Item -Path $smokeStdout, $smokeStderr -Force -ErrorAction SilentlyContinue
    }

    $sizeMb = [Math]::Round(((Get-Item $outputExe).Length / 1MB), 1)
    Write-Host ""
    Write-Host "Build completed successfully!" -ForegroundColor Green
    Write-Host "Executable: $outputExe ($sizeMb MB)" -ForegroundColor Green
}
finally {
    Pop-Location
}
