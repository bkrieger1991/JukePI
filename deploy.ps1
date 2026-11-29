<#
.SYNOPSIS
    Deploys the JukePI .NET 10 + Avalonia Raspberry Pi application via SSH.

.DESCRIPTION
    Publishes JukePI.Pi self-contained for linux-arm64, packages bin/, alarms/,
    scripts/setup_piper.sh, and jukepi-install.sh into a tar.gz archive, uploads
    via scp, installs the app cleanly into $AppDir (/opt/jukepi) with symlink
    /usr/local/bin/jukepi and data directories under $DataDir (/var/lib/jukepi),
    preserving config.json, alarms.json, device_credentials.json, custom assets,
    music/, and alarms/, and restarts jukepi.service.

.EXAMPLE
    .\deploy.ps1 -TargetHost 192.168.178.50
    .\deploy.ps1 192.168.178.50 -CloudServerUrl https://jukepi.example.com -Unpair
    .\deploy.ps1 -TargetHost jukepi.local -Provision
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [Alias("PiHost", "SshHost")]
    [string]$TargetHost = $(if ($env:JUKEPI_SSH_HOST) { $env:JUKEPI_SSH_HOST } else { "jukepi" }),
    [string]$User = $(if ($env:JUKEPI_SSH_USER) { $env:JUKEPI_SSH_USER } else { "jukepi" }),
    [int]$Port = 22,
    [Alias("RemoteDir")]
    [string]$AppDir = "/opt/jukepi",
    [string]$DataDir = "/var/lib/jukepi",
    [string]$ServiceName = "jukepi.service",
    [Alias("CloudHost", "ServerUrl")]
    [string]$CloudServerUrl = $(if ($env:JUKEPI_CLOUD_URL) { $env:JUKEPI_CLOUD_URL } else { "" }),
    [switch]$OverwriteConfig,
    [switch]$Unpair,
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

$NormalizedCloudUrl = Normalize-CloudServerUrl -Value $CloudServerUrl
$dotnetExe = Assert-ToolAvailable -Name "dotnet"
$tarExe = Assert-ToolAvailable -Name "tar.exe"
$scpExe = Assert-ToolAvailable -Name "scp.exe"
$sshExe = Assert-ToolAvailable -Name "ssh.exe"

$piProject = Join-Path $RepoRoot "src\JukePI.Pi\JukePI.Pi.csproj"
if (-not (Test-Path $piProject)) {
    throw "Could not find JukePI.Pi project at $piProject."
}

$stageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("jukepi_stage_{0}" -f ([Guid]::NewGuid().ToString("N")))
$binStage = Join-Path $stageDir "bin"
$archivePath = Join-Path ([System.IO.Path]::GetTempPath()) ("jukepi_deploy_{0}.tar.gz" -f ([Guid]::NewGuid().ToString("N")))
$configLocalPath = Join-Path $RepoRoot "config.json"

try {
    Write-Host "==> Step 1/4: Publishing JukePI.Pi (linux-arm64 self-contained)..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $binStage -Force | Out-Null
    Invoke-CheckedCommand -Executable $dotnetExe -Arguments @(
        "publish", $piProject,
        "-c", "Release",
        "-r", "linux-arm64",
        "--self-contained", "true",
        "-o", $binStage
    ) -FailureMessage "dotnet publish failed"

    Write-Host "==> Step 2/4: Packaging runtime bundle into $archivePath..." -ForegroundColor Cyan
    foreach ($dirName in @("alarms", "scripts")) {
        $src = Join-Path $RepoRoot $dirName
        if (Test-Path $src) {
            Copy-Item -Path $src -Destination (Join-Path $stageDir $dirName) -Recurse -Force
        }
    }
    $installScript = Join-Path $RepoRoot "jukepi-install.sh"
    if (Test-Path $installScript) {
        Copy-Item -Path $installScript -Destination (Join-Path $stageDir "jukepi-install.sh") -Force
    }

    Invoke-CheckedCommand -Executable $tarExe -Arguments @(
        "-czf", $archivePath,
        "-C", $stageDir,
        "."
    ) -FailureMessage "Failed to create deployment archive"

    Write-Host "==> Step 3/4: Uploading package to ${SshTarget}:${Port}..." -ForegroundColor Cyan
    $remoteArchive = "/tmp/jukepi_deploy.tar.gz"
    $remoteConfig = "/tmp/jukepi_deploy_config.json"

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

    Write-Host "==> Step 4/4: Installing app into ${AppDir} and data into ${DataDir} on Raspberry Pi..." -ForegroundColor Cyan
    $overwriteFlag = if ($OverwriteConfig) { "1" } else { "0" }
    $skipRestartFlag = if ($SkipRestart) { "1" } else { "0" }
    $provisionFlag = if ($Provision) { "1" } else { "0" }
    $kioskOnlyFlag = if ($KioskOnly) { "1" } else { "0" }
    $unpairFlag = if ($Unpair) { "1" } else { "0" }

    $remoteScript = @'
set -euo pipefail
APP_DIR="$1"
DATA_DIR="$2"
SERVICE_NAME="$3"
OVERWRITE_CFG="$4"
SKIP_RESTART="$5"
PROVISION="$6"
KIOSK_ONLY="$7"
CLOUD_URL="$8"
UNPAIR="$9"
SSH_USER="$(id -un)"
SSH_GROUP="$(id -gn)"
ARCHIVE="/tmp/jukepi_deploy.tar.gz"
TMP_CFG="/tmp/jukepi_deploy_config.json"
EXTRACT_DIR="/tmp/jukepi_extract_$$"

run_root() {
  if [ "$(id -u)" -eq 0 ]; then
    "$@"
  else
    sudo "$@"
  fi
}

cleanup() {
  rm -rf "$ARCHIVE" "$TMP_CFG" "$EXTRACT_DIR"
}
trap cleanup EXIT

run_root mkdir -p "$APP_DIR" "$DATA_DIR/music" "$DATA_DIR/alarms"
run_root chown -R "${SSH_USER}:${SSH_GROUP}" "$APP_DIR" "$DATA_DIR"
mkdir -p "$EXTRACT_DIR"
tar -xzf "$ARCHIVE" -C "$EXTRACT_DIR"

if [ -d "$EXTRACT_DIR/bin" ]; then
  BACKUP_DIR="/tmp/jukepi_preserve_$$"
  mkdir -p "$BACKUP_DIR"

  for cfg_name in config.json alarms.json device_credentials.json .installed_bundle_sha256; do
    if [ -f "$APP_DIR/$cfg_name" ]; then
      cp -a "$APP_DIR/$cfg_name" "$BACKUP_DIR/$cfg_name"
    fi
  done
  if [ -d "$APP_DIR/assets" ]; then
    cp -a "$APP_DIR/assets" "$BACKUP_DIR/assets"
  fi
  if [ -d "$APP_DIR/scripts" ]; then
    cp -a "$APP_DIR/scripts" "$BACKUP_DIR/scripts"
  fi

  run_root rm -rf "$APP_DIR"
  run_root mv "$EXTRACT_DIR/bin" "$APP_DIR"
  chmod +x "$APP_DIR/JukePI.Pi" 2>/dev/null || true

  if [ -d "$BACKUP_DIR/assets" ]; then
    mkdir -p "$APP_DIR/assets"
    cp -a "$BACKUP_DIR/assets/." "$APP_DIR/assets/"
  fi
  if [ -d "$BACKUP_DIR/scripts" ]; then
    mkdir -p "$APP_DIR/scripts"
    cp -a "$BACKUP_DIR/scripts/." "$APP_DIR/scripts/"
  fi
  for cfg_name in config.json alarms.json device_credentials.json .installed_bundle_sha256; do
    if [ -f "$BACKUP_DIR/$cfg_name" ]; then
      mv "$BACKUP_DIR/$cfg_name" "$APP_DIR/$cfg_name"
    fi
  done
  rm -rf "$BACKUP_DIR"

  run_root ln -sfn "$APP_DIR/JukePI.Pi" /usr/local/bin/jukepi
fi

if [ -d "$EXTRACT_DIR/alarms" ]; then
  cp -an "$EXTRACT_DIR/alarms/." "$DATA_DIR/alarms/" 2>/dev/null || cp -a "$EXTRACT_DIR/alarms/." "$DATA_DIR/alarms/"
fi
if [ -d "$EXTRACT_DIR/scripts" ]; then
  mkdir -p "$APP_DIR/scripts"
  cp -a "$EXTRACT_DIR/scripts/." "$APP_DIR/scripts/"
  for sh_f in "$APP_DIR/scripts/"*.sh; do
    if [ -f "$sh_f" ]; then
      tr -d '\r' < "$sh_f" > "${sh_f}.tmp" && mv "${sh_f}.tmp" "$sh_f"
      chmod +x "$sh_f"
    fi
  done
  if [ -f "$APP_DIR/scripts/uninstall.sh" ]; then
    ln -sfn "$APP_DIR/scripts/uninstall.sh" "$APP_DIR/uninstall.sh"
  fi
fi
if [ -f "$EXTRACT_DIR/jukepi-install.sh" ]; then
  tr -d '\r' < "$EXTRACT_DIR/jukepi-install.sh" > "$APP_DIR/jukepi-install.sh"
  chmod +x "$APP_DIR/jukepi-install.sh"
fi

CFG_PATH="$APP_DIR/config.json"
if [ -f "$TMP_CFG" ]; then
  if [ "$OVERWRITE_CFG" = "1" ] || [ ! -f "$CFG_PATH" ]; then
    mv "$TMP_CFG" "$CFG_PATH"
    echo "[Pi] Installed config.json into $CFG_PATH"
  else
    echo "[Pi] Preserved existing $CFG_PATH (use -OverwriteConfig to replace)"
  fi
fi

if [ -n "$CLOUD_URL" ] && [ -f "$CFG_PATH" ] && command -v jq >/dev/null 2>&1; then
  TMP_JQ="$(mktemp)"
  jq --arg url "$CLOUD_URL" 'del(.network) | .cloud = ((.cloud // {}) + {server_url: $url})' "$CFG_PATH" > "$TMP_JQ"
  mv "$TMP_JQ" "$CFG_PATH"
  echo "[Pi] Updated cloud.server_url in $CFG_PATH -> $CLOUD_URL"
fi

if [ "$UNPAIR" = "1" ]; then
  if [ -f "$APP_DIR/device_credentials.json" ]; then
    rm -f "$APP_DIR/device_credentials.json"
    echo "[Pi] Removed $APP_DIR/device_credentials.json (-Unpair)."
  else
    echo "[Pi] No existing device_credentials.json to remove (-Unpair)."
  fi
fi

run_root chown -R "${SSH_USER}:${SSH_GROUP}" "$APP_DIR" "$DATA_DIR"

if [ "$PROVISION" = "1" ]; then
  echo "[Pi] Running idempotent provisioning script jukepi-install.sh..."
  INSTALL_ARGS=()
  if [ "$KIOSK_ONLY" = "1" ]; then
    INSTALL_ARGS+=(--kiosk-only)
  fi
  if [ "$SKIP_RESTART" = "1" ]; then
    INSTALL_ARGS+=(--no-restart)
  fi
  sudo JUKEPI_USER="$SSH_USER" JUKEPI_APP_DIR="$APP_DIR" JUKEPI_DATA_DIR="$DATA_DIR" bash "$APP_DIR/jukepi-install.sh" ${INSTALL_ARGS[@]+"${INSTALL_ARGS[@]}"}
  exit 0
fi

if [ "$SKIP_RESTART" = "1" ]; then
  echo "[Pi] Skipping service restart (-SkipRestart)."
  exit 0
fi

if command -v systemctl >/dev/null 2>&1 && systemctl cat "$SERVICE_NAME" >/dev/null 2>&1; then
  echo "[Pi] Restarting systemd service $SERVICE_NAME..."
  sudo systemctl restart "$SERVICE_NAME"
  sudo systemctl --no-pager -n 10 status "$SERVICE_NAME" || true
else
  echo "[Pi] NOTE: $SERVICE_NAME not found. Run with -Provision once to install services & dependencies."
fi
'@

    $lfScript = $remoteScript -replace "`r`n", "`n"
    $encodedScript = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($lfScript))
    $remoteCmd = "printf '%s' '$encodedScript' | base64 -d | bash -s -- '$AppDir' '$DataDir' '$ServiceName' '$overwriteFlag' '$skipRestartFlag' '$provisionFlag' '$kioskOnlyFlag' '$NormalizedCloudUrl' '$unpairFlag'"

    Invoke-CheckedCommand -Executable $sshExe -Arguments @(
        "-p", "$Port",
        "-o", "ConnectTimeout=10",
        $SshTarget,
        $remoteCmd
    ) -FailureMessage "Remote installation or restart failed"

    Write-Host "==> Deployment completed successfully." -ForegroundColor Green
}
finally {
    if (Test-Path $stageDir) {
        Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $archivePath) {
        Remove-Item -Path $archivePath -Force -ErrorAction SilentlyContinue
    }
}
