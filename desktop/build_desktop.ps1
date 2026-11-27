<#
.SYNOPSIS
    Builds the Windows-only Portable Single-EXE for JoniBox Manager (Electron + React + TypeScript).
#>
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$ForceBinaries
)

$ErrorActionPreference = "Stop"
$DesktopRoot = $PSScriptRoot

Push-Location $DesktopRoot
try {
    Write-Host "==> Step 1/5: Preparing bundled Windows binaries (ffmpeg, ffprobe, yt-dlp)..." -ForegroundColor Cyan
    if ($ForceBinaries) {
        & (Join-Path $DesktopRoot "scripts\prepare-binaries.ps1") -Force
    } else {
        & (Join-Path $DesktopRoot "scripts\prepare-binaries.ps1")
    }

    Write-Host "==> Step 2/5: Running TypeScript typecheck..." -ForegroundColor Cyan
    npm run typecheck
    if ($LASTEXITCODE -ne 0) { throw "TypeScript typecheck failed." }

    if (-not $SkipTests) {
        Write-Host "==> Step 3/5: Running Vitest unit tests..." -ForegroundColor Cyan
        npm test
        if ($LASTEXITCODE -ne 0) { throw "Vitest suite failed." }
    } else {
        Write-Host "==> Step 3/5: Skipping unit tests (-SkipTests)." -ForegroundColor Yellow
    }

    Write-Host "==> Step 4/5: Building Electron portable EXE..." -ForegroundColor Cyan
    npm run dist:win
    if ($LASTEXITCODE -ne 0) { throw "Electron portable build failed." }

    $exePath = Join-Path $DesktopRoot "dist\JoniBoxManager.exe"
    if (-not (Test-Path $exePath)) {
        throw "Expected portable EXE not found at: $exePath"
    }

    Write-Host "==> Step 5/5: Running bundled binary smoke checks..." -ForegroundColor Cyan
    $ytdlpOut = & (Join-Path $DesktopRoot "resources\bin\yt-dlp.exe") --version
    if ($LASTEXITCODE -ne 0) { throw "yt-dlp.exe smoke check failed." }
    $ytdlpVer = ($ytdlpOut | Select-Object -First 1).Trim()
    if (-not $ytdlpVer) { throw "yt-dlp.exe smoke check returned empty version." }

    $ffmpegOut = & (Join-Path $DesktopRoot "resources\bin\ffmpeg.exe") -version
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg.exe smoke check failed." }
    $ffmpegVer = ($ffmpegOut | Select-Object -First 1).Trim()
    if (-not $ffmpegVer) { throw "ffmpeg.exe smoke check returned empty version." }

    $sizeMb = [Math]::Round(((Get-Item $exePath).Length / 1MB), 1)
    Write-Host ""
    Write-Host "Build completed successfully!" -ForegroundColor Green
    Write-Host "Executable: $exePath ($sizeMb MB)" -ForegroundColor Green
    Write-Host "yt-dlp.exe: $ytdlpVer" -ForegroundColor Green
    Write-Host "ffmpeg.exe: $ffmpegVer" -ForegroundColor Green
}
finally {
    Pop-Location
}
