<#
.SYNOPSIS
    Prepares external Windows binaries (ffmpeg.exe, ffprobe.exe, yt-dlp.exe) in desktop/resources/bin.
#>
[CmdletBinding()]
param(
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$DesktopRoot = Split-Path -Path $PSScriptRoot -Parent
$BinDir = Join-Path $DesktopRoot "resources\bin"
New-Item -ItemType Directory -Path $BinDir -Force | Out-Null

function Find-LocalBinary {
    param([string]$Name)
    $existing = Join-Path $BinDir $Name
    if ((Test-Path $existing) -and (-not $Force)) {
        return $existing
    }

    $cmd = Get-Command $Name -ErrorAction SilentlyContinue
    if ($cmd -and (Test-Path $cmd.Source)) {
        return $cmd.Source
    }

    $wingetRoot = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages"
    if (Test-Path $wingetRoot) {
        $found = Get-ChildItem -Path $wingetRoot -Filter $Name -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($found) {
            return $found.FullName
        }
    }

    foreach ($candidate in @(
        "C:\ffmpeg\bin\$Name",
        "C:\Program Files\ffmpeg\bin\$Name",
        (Join-Path $env:LOCALAPPDATA "Programs\ffmpeg\bin\$Name")
    )) {
        if (Test-Path $candidate) {
            return $candidate
        }
    }
    return $null
}

foreach ($binName in @("ffmpeg.exe", "ffprobe.exe")) {
    $target = Join-Path $BinDir $binName
    if ((Test-Path $target) -and (-not $Force)) {
        Write-Host "[OK] $binName already in $target" -ForegroundColor Green
        continue
    }
    $source = Find-LocalBinary -Name $binName
    if (-not $source) {
        throw "Could not locate $binName. Install FFmpeg (e.g. winget install Gyan.FFmpeg) or add it to PATH."
    }
    if ($source -ne $target) {
        Copy-Item -Path $source -Destination $target -Force
    }
    Write-Host "[OK] Copied $binName from $source" -ForegroundColor Green
}

$ytdlpTarget = Join-Path $BinDir "yt-dlp.exe"
if ((Test-Path $ytdlpTarget) -and (-not $Force)) {
    Write-Host "[OK] yt-dlp.exe already in $ytdlpTarget" -ForegroundColor Green
} else {
    $ytdlpUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe"
    Write-Host "Downloading yt-dlp.exe from $ytdlpUrl ..." -ForegroundColor Cyan
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $ytdlpUrl -OutFile $ytdlpTarget -UseBasicParsing
    Write-Host "[OK] Downloaded yt-dlp.exe to $ytdlpTarget" -ForegroundColor Green
}
