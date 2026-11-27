<#
.SYNOPSIS
    Semi-manual SSH deployment script for updating JoniBox on the Raspberry Pi.

.DESCRIPTION
    Compiles local Python modules as a pre-flight check, packages runtime code
    and assets into a tar.gz archive (excluding caches, tests, and local album
    folders), uploads via scp, extracts atomically on the Raspberry Pi while
    preserving existing albums, config.json, and device_credentials.json,
    optionally sets cloud.server_url / unpairs the device, ensures required
    Python cloud dependencies (websockets, segno, httpx) are installed, and
    restarts the JoniBox service or standalone process.

.EXAMPLE
    .\deploy.ps1 -TargetHost 192.168.178.50
    .\deploy.ps1 192.168.178.50 -CloudServerUrl http://192.168.178.20:5000 -Unpair
    .\deploy.ps1 -TargetHost jonibox.local -CloudHost https://jonibox.example.com
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [Alias("PiHost", "SshHost")]
    [string]$TargetHost = $(if ($env:JONIBOX_SSH_HOST) { $env:JONIBOX_SSH_HOST } else { "jonibox" }),
    [string]$User = $(if ($env:JONIBOX_SSH_USER) { $env:JONIBOX_SSH_USER } else { "jonibox" }),
    [int]$Port = 22,
    [string]$RemoteDir = "/home/jonibox",
    [string]$ServiceName = "jonibox.service",
    [Alias("CloudHost", "ServerUrl")]
    [string]$CloudServerUrl = $(if ($env:JONIBOX_CLOUD_URL) { $env:JONIBOX_CLOUD_URL } else { "" }),
    [switch]$OverwriteConfig,
    [switch]$Unpair,
    [switch]$SkipDeps,
    [switch]$SkipRestart,
    [Alias("RunInstall")]
    [switch]$Provision,
    [switch]$KioskOnly
)

$ErrorActionPreference = "Stop"
$RepoRoot = $PSScriptRoot
$SshTarget = "${User}@${TargetHost}"

function Normalize-CloudServerUrl {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) {
        return ""
    }
    $trimmed = $Value.Trim().TrimEnd("/")
    if ($trimmed.Contains("'") -or $trimmed.Contains('"') -or ($trimmed -match '\s')) {
        throw "CloudServerUrl '$Value' contains invalid characters."
    }
    if ($trimmed -notmatch '^https?://') {
        if ($trimmed -match '^(localhost|127\.|10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)') {
            $trimmed = "http://$trimmed"
        } else {
            $trimmed = "https://$trimmed"
        }
    }
    return $trimmed
}

$NormalizedCloudUrl = Normalize-CloudServerUrl -Value $CloudServerUrl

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

Write-Host "==> Step 1/4: Running local Python syntax pre-flight check..." -ForegroundColor Cyan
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
    Write-Host "==> Step 2/4: Packaging runtime files into $archivePath..." -ForegroundColor Cyan
    $includeItems = New-Object System.Collections.Generic.List[string]
    foreach ($candidate in @("jonibox", "assets", "Alarms", "scripts", "requirements.txt", "INSTALL.md", "jonibox-install.sh", "music/idle_mascot_day.jpg", "music/idle_mascot_evening.jpg", "music/bedtime_mascot.jpg")) {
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

    Write-Host "==> Step 3/4: Uploading package to ${SshTarget}:${Port}..." -ForegroundColor Cyan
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

    Write-Host "==> Step 4/4: Installing files on Raspberry Pi and updating runtime..." -ForegroundColor Cyan
    $overwriteFlag = if ($OverwriteConfig) { "1" } else { "0" }
    $skipRestartFlag = if ($SkipRestart) { "1" } else { "0" }
    $provisionFlag = if ($Provision) { "1" } else { "0" }
    $kioskOnlyFlag = if ($KioskOnly) { "1" } else { "0" }
    $unpairFlag = if ($Unpair) { "1" } else { "0" }
    $skipDepsFlag = if ($SkipDeps) { "1" } else { "0" }

    $remoteScript = @'
set -euo pipefail
REMOTE_DIR="$1"
SERVICE_NAME="$2"
OVERWRITE_CFG="$3"
SKIP_RESTART="$4"
PROVISION="$5"
KIOSK_ONLY="$6"
CLOUD_URL="$7"
UNPAIR="$8"
SKIP_DEPS="$9"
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
chmod +x "$REMOTE_DIR/scripts/setup_piper.sh" 2>/dev/null || true

if [ -f "$TMP_CFG" ]; then
  if [ "$OVERWRITE_CFG" = "1" ] || [ ! -f "$REMOTE_DIR/config.json" ]; then
    mv "$TMP_CFG" "$REMOTE_DIR/config.json"
    echo "[Pi] Installed config.json into $REMOTE_DIR/config.json"
  else
    echo "[Pi] Preserved existing $REMOTE_DIR/config.json (use -OverwriteConfig to replace)"
  fi
fi

if [ -n "$CLOUD_URL" ] && [ -f "$REMOTE_DIR/config.json" ]; then
  python3 - "$REMOTE_DIR/config.json" "$CLOUD_URL" <<'PY'
import json, sys
cfg_path, cloud_url = sys.argv[1], sys.argv[2]
with open(cfg_path, "r", encoding="utf-8") as f:
    data = json.load(f)
data.pop("network", None)
cloud = data.get("cloud")
if not isinstance(cloud, dict):
    cloud = {}
cloud["server_url"] = cloud_url
data["cloud"] = cloud
with open(cfg_path, "w", encoding="utf-8") as f:
    json.dump(data, f, indent=2, ensure_ascii=False)
    f.write("\n")
PY
  echo "[Pi] Updated cloud.server_url in $REMOTE_DIR/config.json -> $CLOUD_URL"
fi

if [ "$UNPAIR" = "1" ]; then
  if [ -f "$REMOTE_DIR/device_credentials.json" ]; then
    rm -f "$REMOTE_DIR/device_credentials.json"
    echo "[Pi] Removed $REMOTE_DIR/device_credentials.json (-Unpair)."
  else
    echo "[Pi] No existing device_credentials.json to remove (-Unpair)."
  fi
fi

if [ "$SKIP_DEPS" != "1" ]; then
  if ! python3 -c "import websockets, segno, httpx" >/dev/null 2>&1; then
    echo "[Pi] Installing missing Python cloud dependencies (websockets, segno, httpx)..."
    python3 -m pip install --user --break-system-packages -r "$REMOTE_DIR/requirements.txt" \
      || python3 -m pip install --user -r "$REMOTE_DIR/requirements.txt"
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
    $remoteCmd = "printf '%s' '$encodedScript' | base64 -d | bash -s -- '$RemoteDir' '$ServiceName' '$overwriteFlag' '$skipRestartFlag' '$provisionFlag' '$kioskOnlyFlag' '$NormalizedCloudUrl' '$unpairFlag' '$skipDepsFlag'"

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
