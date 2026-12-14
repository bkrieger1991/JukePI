<#
.SYNOPSIS
    Downloads external media tools (yt-dlp, ffmpeg, ffprobe, deno) for local
    development and testing of JukePI.DesktopImporter on Windows.

.DESCRIPTION
    Places the binaries into src/JukePI.DesktopImporter/resources/bin/ (gitignored),
    where JukePI.DesktopImporter.csproj and BinaryLocator automatically pick them up
    for local builds, debugging, and testing — matching the GitHub Actions release bundle.

.EXAMPLE
    .\scripts\fetch-desktop-media-tools.ps1
    .\scripts\fetch-desktop-media-tools.ps1 -Force
    .\scripts\fetch-desktop-media-tools.ps1 -OnlyYtdlp
#>
[CmdletBinding()]
param(
    [switch]$Force,
    [switch]$OnlyYtdlp
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$binDir = Join-Path $repoRoot 'src\JukePI.DesktopImporter\resources\bin'
$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("jukepi-media-tools-{0}" -f ([Guid]::NewGuid().ToString('N')))

New-Item -ItemType Directory -Force -Path $binDir, $tmpDir | Out-Null

function Invoke-Download {
    param(
        [Parameter(Mandatory = $true)][string]$Url,
        [Parameter(Mandatory = $true)][string]$OutFile
    )
    if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
        & curl.exe -fsSL --retry 3 --retry-delay 3 -o $OutFile $Url
        if ($LASTEXITCODE -ne 0) {
            throw "curl.exe failed downloading $Url (exit code $LASTEXITCODE)."
        }
    } else {
        Invoke-WebRequest -Uri $Url -OutFile $OutFile -UseBasicParsing
    }
}

try {
    # 1. yt-dlp.exe
    $ytdlpPath = Join-Path $binDir 'yt-dlp.exe'
    if ($Force -or -not (Test-Path $ytdlpPath)) {
        Write-Host '==> Downloading yt-dlp.exe...' -ForegroundColor Cyan
        Invoke-Download -Url 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe' -OutFile $ytdlpPath
    } else {
        Write-Host '==> yt-dlp.exe already exists (use -Force to update).' -ForegroundColor DarkGray
    }

    if (-not $OnlyYtdlp) {
        # 2. ffmpeg.exe & ffprobe.exe (BtbN Win64 GPL build)
        $ffmpegPath = Join-Path $binDir 'ffmpeg.exe'
        $ffprobePath = Join-Path $binDir 'ffprobe.exe'
        if ($Force -or -not (Test-Path $ffmpegPath) -or -not (Test-Path $ffprobePath)) {
            Write-Host '==> Downloading FFmpeg (win64-gpl)...' -ForegroundColor Cyan
            $ffmpegZip = Join-Path $tmpDir 'ffmpeg.zip'
            $ffmpegExtract = Join-Path $tmpDir 'ffmpeg'
            Invoke-Download -Url 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip' -OutFile $ffmpegZip
            Expand-Archive -Path $ffmpegZip -DestinationPath $ffmpegExtract -Force
            foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe')) {
                $found = Get-ChildItem -Path $ffmpegExtract -Recurse -Filter $tool | Select-Object -First 1
                if (-not $found) { throw "$tool not found in FFmpeg archive." }
                Copy-Item -Path $found.FullName -Destination (Join-Path $binDir $tool) -Force
            }
        } else {
            Write-Host '==> ffmpeg.exe and ffprobe.exe already exist (use -Force to update).' -ForegroundColor DarkGray
        }

        # 3. deno.exe (JS runtime for yt-dlp YouTube extraction)
        $denoPath = Join-Path $binDir 'deno.exe'
        if ($Force -or -not (Test-Path $denoPath)) {
            Write-Host '==> Downloading deno.exe...' -ForegroundColor Cyan
            $denoZip = Join-Path $tmpDir 'deno.zip'
            $denoExtract = Join-Path $tmpDir 'deno'
            Invoke-Download -Url 'https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip' -OutFile $denoZip
            Expand-Archive -Path $denoZip -DestinationPath $denoExtract -Force
            $denoExe = Get-ChildItem -Path $denoExtract -Recurse -Filter 'deno.exe' | Select-Object -First 1
            if (-not $denoExe) { throw 'deno.exe not found in Deno archive.' }
            Copy-Item -Path $denoExe.FullName -Destination $denoPath -Force
        } else {
            Write-Host '==> deno.exe already exists (use -Force to update).' -ForegroundColor DarkGray
        }
    }

    Write-Host "`nInstalled tools in ${binDir}:" -ForegroundColor Green
    Get-ChildItem -Path $binDir -Filter '*.exe' |
        Select-Object Name, @{ Name = 'SizeMB'; Expression = { [math]::Round($_.Length / 1MB, 1) } } |
        Format-Table -AutoSize
}
finally {
    if (Test-Path $tmpDir) {
        Remove-Item -Recurse -Force $tmpDir -ErrorAction SilentlyContinue
    }
}
