<#
.SYNOPSIS
    Semi-manual SSH deployment script for updating JoniBox on the Raspberry Pi.

.DESCRIPTION
    Compiles local Python modules as a pre-flight check, packages runtime code
    and assets into a tar.gz archive (excluding caches, tests, and local album
    folders), uploads via scp, extracts atomically on the Raspberry Pi while
    preserving existing albums and config.json, and restarts the JoniBox service
    or standalone process.
#>
[CmdletBinding()]
param(
    [string]$TargetHost = $(if ($env:JONIBOX_SSH_HOST) { $env:JONIBOX_SSH_HOST } else { "jonibox" }),
    [string]$User = $(if ($env:JONIBOX_SSH_USER) { $env:JONIBOX_SSH_USER } else { "jonibox" }),
    [int]$Port = 22,
    [string]$RemoteDir = "/home/jonibox",
    [string]$ServiceName = "jonibox.service",
    [switch]$OverwriteConfig,
    [switch]$SkipRestart,
    [switch]$SkipWebBuild,
    [Alias("RunInstall")]
    [switch]$Provision,
    [switch]$KioskOnly,
    [switch]$FixSmb
)

$ErrorActionPreference = "Stop"
$RepoRoot = $PSScriptRoot
$SshTarget = "${User}@${TargetHost}"

function Assert-ToolAvailable {
    param([Parameter(Mandatory = $true)][string]$Name)
    $cmd = Get-Command $Name -ErrorAction SilentlyContinue
    if (-not $cmd) {
        throw "Required command '$Name' was not found on PATH."
    }
    return $cmd.Source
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

$pythonExe = Assert-ToolAvailable -Name "python"
$tarExe = Assert-ToolAvailable -Name "tar.exe"
$scpExe = Assert-ToolAvailable -Name "scp.exe"
$sshExe = Assert-ToolAvailable -Name "ssh.exe"

$pwaDir = Join-Path $RepoRoot "pwa"
if ((-not $SkipWebBuild) -and (Test-Path (Join-Path $pwaDir "package.json"))) {
    Write-Host "==> Step 1/5: Building React PWA WebApp into jonibox/web/..." -ForegroundColor Cyan
    $npmExe = Assert-ToolAvailable -Name "npm"
    Push-Location $pwaDir
    try {
        if (-not (Test-Path (Join-Path $pwaDir "node_modules"))) {
            Invoke-CheckedCommand -Executable $npmExe -Arguments @("install") `
                -FailureMessage "PWA npm install failed"
        }
        Invoke-CheckedCommand -Executable $npmExe -Arguments @("run", "build") `
            -FailureMessage "PWA React/Vite build failed"
    }
    finally {
        Pop-Location
    }
} else {
    Write-Host "==> Step 1/5: Skipping PWA WebApp build." -ForegroundColor Yellow
}

Write-Host "==> Step 2/5: Running local syntax pre-flight check..." -ForegroundColor Cyan
Push-Location $RepoRoot
try {
    Invoke-CheckedCommand -Executable $pythonExe -Arguments @("-m", "compileall", "-q", "jonibox") `
        -FailureMessage "Local Python syntax check failed"
}
finally {
    Pop-Location
}

$archivePath = Join-Path ([System.IO.Path]::GetTempPath()) ("jonibox_deploy_{0}.tar.gz" -f ([Guid]::NewGuid().ToString("N")))
$configLocalPath = Join-Path $RepoRoot "config.json"

try {
    Write-Host "==> Step 3/5: Packaging runtime files into $archivePath..." -ForegroundColor Cyan
    $includeItems = New-Object System.Collections.Generic.List[string]
    foreach ($candidate in @("jonibox", "assets", "Alarms", "scripts", "INSTALL.md", "jonibox-install.sh", "music/idle_mascot_day.jpg", "music/idle_mascot_evening.jpg", "music/bedtime_mascot.jpg")) {
        $fullCandidate = Join-Path $RepoRoot $candidate
        if (Test-Path $fullCandidate) {
            $includeItems.Add($candidate)
        }
    }
    if (-not $includeItems.Contains("jonibox")) {
        throw "Could not find 'jonibox/' directory in $RepoRoot."
    }

    $tarArgs = @(
        "--exclude=__pycache__",
        "--exclude=*.pyc",
        "--exclude=*.pyo",
        "--exclude=*.onnx",
        "--exclude=*.onnx.json",
        "-czf", $archivePath
    ) + $includeItems.ToArray()

    Push-Location $RepoRoot
    try {
        Invoke-CheckedCommand -Executable $tarExe -Arguments $tarArgs `
            -FailureMessage "Failed to create deployment archive"
    }
    finally {
        Pop-Location
    }

    Write-Host "==> Step 4/5: Uploading package to ${SshTarget}:${Port}..." -ForegroundColor Cyan
    $remoteArchive = "/tmp/jonibox_deploy.tar.gz"
    $remoteConfig = "/tmp/jonibox_deploy_config.json"

    Invoke-CheckedCommand -Executable $scpExe -Arguments @(
        "-P", "$Port",
        "-o", "ConnectTimeout=10",
        $archivePath,
        "${SshTarget}:${remoteArchive}"
    ) -FailureMessage "Failed to upload deployment archive via scp"

    if (Test-Path $configLocalPath) {
        Invoke-CheckedCommand -Executable $scpExe -Arguments @(
            "-P", "$Port",
            "-o", "ConnectTimeout=10",
            $configLocalPath,
            "${SshTarget}:${remoteConfig}"
        ) -FailureMessage "Failed to upload config.json via scp"
    }

    Write-Host "==> Step 5/5: Installing files on Raspberry Pi and updating runtime..." -ForegroundColor Cyan
    $overwriteFlag = if ($OverwriteConfig) { "1" } else { "0" }
    $skipRestartFlag = if ($SkipRestart) { "1" } else { "0" }
    $provisionFlag = if ($Provision) { "1" } else { "0" }
    $kioskOnlyFlag = if ($KioskOnly) { "1" } else { "0" }
    $fixSmbFlag = if ($FixSmb) { "1" } else { "0" }

    $remoteScript = @'
set -euo pipefail
REMOTE_DIR="$1"
SERVICE_NAME="$2"
OVERWRITE_CFG="$3"
SKIP_RESTART="$4"
PROVISION="$5"
KIOSK_ONLY="$6"
FIX_SMB="$7"
ARCHIVE="/tmp/jonibox_deploy.tar.gz"
TMP_CFG="/tmp/jonibox_deploy_config.json"

cleanup() {
  rm -f "$ARCHIVE" "$TMP_CFG"
}
trap cleanup EXIT

mkdir -p "$REMOTE_DIR" "$REMOTE_DIR/music" "$REMOTE_DIR/assets" "$REMOTE_DIR/assets/piper" "$REMOTE_DIR/Alarms" "$REMOTE_DIR/scripts"
rm -rf "$REMOTE_DIR/jonibox"
tar -xzf "$ARCHIVE" -C "$REMOTE_DIR"
chmod +x "$REMOTE_DIR/jonibox/main.py"
chmod +x "$REMOTE_DIR/jonibox-install.sh" 2>/dev/null || true
chmod +x "$REMOTE_DIR/scripts/setup_https.sh" 2>/dev/null || true
chmod +x "$REMOTE_DIR/scripts/setup_piper.sh" 2>/dev/null || true
chmod +x "$REMOTE_DIR/scripts/setup_smb.sh" 2>/dev/null || true

if [ -f "$TMP_CFG" ]; then
  if [ "$OVERWRITE_CFG" = "1" ] || [ ! -f "$REMOTE_DIR/config.json" ]; then
    mv "$TMP_CFG" "$REMOTE_DIR/config.json"
    echo "[Pi] Installed config.json into $REMOTE_DIR/config.json"
  else
    echo "[Pi] Preserved existing $REMOTE_DIR/config.json (use -OverwriteConfig to replace)"
  fi
fi

if [ "$PROVISION" = "1" ]; then
  echo "[Pi] Running idempotent provisioning script jonibox-install.sh..."
  INSTALL_ARGS=()
  if [ "$KIOSK_ONLY" = "1" ]; then
    INSTALL_ARGS+=(--kiosk-only)
  fi
  if [ "$SKIP_RESTART" = "1" ]; then
    INSTALL_ARGS+=(--no-restart)
  fi
  sudo JONIBOX_USER="$(id -un)" JONIBOX_DIR="$REMOTE_DIR" bash "$REMOTE_DIR/jonibox-install.sh" ${INSTALL_ARGS[@]+"${INSTALL_ARGS[@]}"}
  exit 0
fi

if [ "$FIX_SMB" = "1" ]; then
  echo "[Pi] Repairing Samba [Musik] share configuration and Windows SMB credentials..."
  sudo JONIBOX_USER="$(id -un)" JONIBOX_DIR="$REMOTE_DIR" bash "$REMOTE_DIR/scripts/setup_smb.sh"
fi

if [ "$SKIP_RESTART" = "1" ]; then
  echo "[Pi] Skipping service/process restart (-SkipRestart)."
  exit 0
fi

if command -v systemctl >/dev/null 2>&1 && systemctl cat "$SERVICE_NAME" >/dev/null 2>&1; then
  echo "[Pi] Restarting systemd service $SERVICE_NAME..."
  sudo systemctl restart "$SERVICE_NAME"
  sudo systemctl --no-pager -n 10 status "$SERVICE_NAME" || true
else
  echo "[Pi] No $SERVICE_NAME unit found; restarting standalone Python process..."
  pkill -TERM -f 'jonibox(/main\.py|-prototype\.py)' || true
  sleep 1
  if pgrep -f 'jonibox(/main\.py|-prototype\.py)' >/dev/null 2>&1; then
    pkill -KILL -f 'jonibox(/main\.py|-prototype\.py)' || true
    sleep 0.5
  fi
  UID_NUM="$(id -u)"
  nohup env DISPLAY=:0 XDG_RUNTIME_DIR="/run/user/$UID_NUM" WAYLAND_DISPLAY=wayland-0 SDL_AUDIODRIVER=dummy \
    python3 "$REMOTE_DIR/jonibox/main.py" \
    > "$REMOTE_DIR/jonibox.log" 2>&1 < /dev/null &
  NEW_PID=$!
  sleep 1
  if kill -0 "$NEW_PID" >/dev/null 2>&1; then
    echo "[Pi] JoniBox started in background (PID $NEW_PID). Log: $REMOTE_DIR/jonibox.log"
  else
    echo "[Pi] ERROR: JoniBox process exited unexpectedly. Last log lines:"
    tail -n 20 "$REMOTE_DIR/jonibox.log" || true
    exit 1
  fi
fi
'@

    $lfScript = $remoteScript -replace "`r`n", "`n"
    $encodedScript = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($lfScript))
    $remoteCmd = "printf '%s' '$encodedScript' | base64 -d | bash -s -- '$RemoteDir' '$ServiceName' '$overwriteFlag' '$skipRestartFlag' '$provisionFlag' '$kioskOnlyFlag' '$fixSmbFlag'"

    Invoke-CheckedCommand -Executable $sshExe -Arguments @(
        "-p", "$Port",
        "-o", "ConnectTimeout=10",
        $SshTarget,
        $remoteCmd
    ) -FailureMessage "Remote installation or restart failed"

    Write-Host "==> Deployment completed successfully." -ForegroundColor Green
}
finally {
    if (Test-Path $archivePath) {
        Remove-Item -Path $archivePath -Force -ErrorAction SilentlyContinue
    }
}
