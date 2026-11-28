#!/usr/bin/env bash
# One-command Raspberry Pi bootstrap & automatic cloud pairing script for JoniBox.
# Designed for: curl -fsSL <server>/api/setup/bootstrap.sh | bash -s -- --token <jb_prov_...> --server <url>
set -euo pipefail

TOKEN=""
SERVER_URL=""
SKIP_PIPER=0
PIPER_VOICE="thorsten"
NO_REBOOT=0
CLI_USER=""
CLI_DIR=""

TARGET_USER=""
TARGET_GROUP=""
TARGET_DIR=""

VALIDATED_DEVICE_NAME=""
VALIDATED_HOUSEHOLD_NAME=""
VALIDATED_BUNDLE_SHA256=""
VALIDATED_BUNDLE_VERSION=""
VALIDATED_SERVER_URL=""

CLAIMED_DEVICE_ID=""
CLAIMED_DEVICE_NAME=""
CLAIMED_DEVICE_TOKEN=""
CLAIMED_SERVER_URL=""

NEEDS_REBOOT=0

log_step() {
  echo ""
  echo "==> $*"
}

log_info() {
  echo "    $*"
}

log_warn() {
  echo "    WARNING: $*" >&2
}

log_error() {
  echo "ERROR: $*" >&2
}

print_usage() {
  cat <<'USAGE'
Usage: bootstrap-pi.sh --token <jb_prov_...> --server <https://...> [OPTIONS]

Installs JoniBox on Raspberry Pi OS (Bookworm with desktop), configures Kiosk Mode,
Silent Boot, Plymouth, Piper TTS, and automatically pairs the device with your household.

Required:
  --token <token>        One-time provisioning token (jb_prov_...) from JoniBox Cloud
  --server <url>         Base URL of your JoniBox Cloud instance (http:// or https://)

Options:
  --skip-piper           Skip offline Piper TTS installation (espeak-ng fallback remains)
  --piper-voice <name>   Piper voice to install: thorsten (default), kerstin, or both
  --no-reboot            Do not automatically reboot at the end even if reboot is needed
  --user <name>          Target Linux username on the Raspberry Pi (auto-detected)
  --dir <path>           Target installation directory (default: user's home directory)
  -h, --help             Show this help message and exit
USAGE
}

parse_args() {
  TOKEN=""
  SERVER_URL=""
  SKIP_PIPER=0
  PIPER_VOICE="thorsten"
  NO_REBOOT=0
  CLI_USER=""
  CLI_DIR=""

  while (($# > 0)); do
    case "$1" in
      --token)
        if (($# < 2)); then
          log_error "Missing value for --token."
          return 1
        fi
        TOKEN="$2"
        shift
        ;;
      --server)
        if (($# < 2)); then
          log_error "Missing value for --server."
          return 1
        fi
        SERVER_URL="${2%/}"
        shift
        ;;
      --skip-piper)
        SKIP_PIPER=1
        ;;
      --piper-voice)
        if (($# < 2)); then
          log_error "Missing value for --piper-voice."
          return 1
        fi
        PIPER_VOICE="$2"
        shift
        ;;
      --no-reboot)
        NO_REBOOT=1
        ;;
      --user)
        if (($# < 2)); then
          log_error "Missing value for --user."
          return 1
        fi
        CLI_USER="$2"
        shift
        ;;
      --dir)
        if (($# < 2)); then
          log_error "Missing value for --dir."
          return 1
        fi
        CLI_DIR="$2"
        shift
        ;;
      -h|--help)
        print_usage
        exit 0
        ;;
      *)
        log_error "Unknown option '$1'. Run with --help for usage."
        return 1
        ;;
    esac
    shift
  done

  if [[ -z "$TOKEN" ]]; then
    log_error "Missing required option --token."
    return 1
  fi
  if [[ "$TOKEN" != jb_prov_* ]]; then
    log_error "Invalid --token format: expected a provisioning token starting with 'jb_prov_'."
    return 1
  fi
  if [[ -z "$SERVER_URL" ]]; then
    log_error "Missing required option --server."
    return 1
  fi
  if [[ "$SERVER_URL" != http://* && "$SERVER_URL" != https://* ]]; then
    log_error "Invalid --server URL '$SERVER_URL': must start with http:// or https://."
    return 1
  fi
  case "$PIPER_VOICE" in
    thorsten|kerstin|both)
      ;;
    *)
      log_error "Invalid --piper-voice '$PIPER_VOICE'. Expected 'thorsten', 'kerstin', or 'both'."
      return 1
      ;;
  esac
  return 0
}

run_root() {
  if [[ "$(id -u)" -eq 0 ]] || [[ "${JONIBOX_NO_SUDO:-0}" == "1" ]]; then
    "$@"
  else
    sudo "$@"
  fi
}

run_as_target_user() {
  if [[ "$(id -un)" == "$TARGET_USER" ]] || [[ "${JONIBOX_NO_SUDO:-0}" == "1" ]]; then
    "$@"
  else
    run_root sudo -u "$TARGET_USER" "$@"
  fi
}

compute_sha256() {
  local file_path="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$file_path" | awk '{print tolower($1)}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$file_path" | awk '{print tolower($1)}'
  else
    python3 -c 'import hashlib, sys; h = hashlib.sha256(); f = open(sys.argv[1], "rb"); [h.update(c) for c in iter(lambda: f.read(65536), b"")]; f.close(); print(h.hexdigest())' "$file_path"
  fi
}

json_extract() {
  local json_file="$1"
  local key="$2"
  if command -v python3 >/dev/null 2>&1; then
    python3 - "$json_file" "$key" <<'PYEOF'
import json
import sys

with open(sys.argv[1], "r", encoding="utf-8") as handle:
    data = json.load(handle)
val = data.get(sys.argv[2], "")
if val is None:
    print("")
elif isinstance(val, bool):
    print("true" if val else "false")
else:
    print(str(val))
PYEOF
  else
    # Minimal fallback if python3 is not yet installed before apt step
    sed -nE "s/.*\"${key}\"[[:space:]]*:[[:space:]]*\"([^\"]*)\".*/\1/p" "$json_file" | head -n 1
  fi
}

resolve_target_user_and_dir() {
  local candidate="${CLI_USER:-${JONIBOX_USER:-}}"
  if [[ -z "$candidate" ]]; then
    candidate="${SUDO_USER:-$(id -un)}"
  fi
  if [[ "$candidate" == "root" ]]; then
    if id jonibox >/dev/null 2>&1; then
      candidate="jonibox"
    else
      local uid1000
      uid1000="$(getent passwd 1000 2>/dev/null | cut -d: -f1 || true)"
      if [[ -n "$uid1000" ]]; then
        candidate="$uid1000"
      else
        log_error "Running as root and no target non-root user found. Specify --user <name>."
        return 1
      fi
    fi
  fi

  if ! id "$candidate" >/dev/null 2>&1; then
    log_error "Target user '$candidate' does not exist on this system."
    return 1
  fi

  TARGET_USER="$candidate"
  TARGET_GROUP="$(id -gn "$TARGET_USER")"

  if [[ -n "$CLI_DIR" ]]; then
    TARGET_DIR="${CLI_DIR%/}"
  else
    local passwd_home=""
    passwd_home="$(getent passwd "$TARGET_USER" 2>/dev/null | cut -d: -f6 || true)"
    if [[ -n "$passwd_home" && "$passwd_home" != "/" ]]; then
      TARGET_DIR="${passwd_home%/}"
    else
      TARGET_DIR="/home/${TARGET_USER}"
    fi
  fi
  return 0
}

check_preflight() {
  log_step "[1/7] Running pre-flight checks..."
  resolve_target_user_and_dir

  log_info "Target user: ${TARGET_USER} (group: ${TARGET_GROUP})"
  log_info "Install directory: ${TARGET_DIR}"

  # Verify required tools
  local missing_tools=()
  for tool in curl tar; do
    if ! command -v "$tool" >/dev/null 2>&1; then
      missing_tools+=("$tool")
    fi
  done
  if ! command -v sha256sum >/dev/null 2>&1 && ! command -v shasum >/dev/null 2>&1 && ! command -v python3 >/dev/null 2>&1; then
    missing_tools+=("sha256sum")
  fi
  if ((${#missing_tools[@]} > 0)); then
    log_error "Missing required tools: ${missing_tools[*]}."
    return 1
  fi

  # Verify sudo privileges (handle piped stdin from curl | bash via /dev/tty)
  if [[ "$(id -u)" -ne 0 && "${JONIBOX_NO_SUDO:-0}" != "1" ]]; then
    if ! command -v sudo >/dev/null 2>&1; then
      log_error "sudo is required to install packages and configure systemd."
      return 1
    fi
    if ! sudo -n true >/dev/null 2>&1; then
      if [[ -r /dev/tty ]]; then
        log_info "Administrator privileges are required. Please enter your sudo password:"
        sudo -v </dev/tty
      else
        log_error "sudo requires a password, but no interactive TTY (/dev/tty) is available."
        return 1
      fi
    fi
  fi

  # Verify free disk space on /
  if command -v df >/dev/null 2>&1; then
    local free_mb
    free_mb="$(df -Pm / 2>/dev/null | awk 'NR==2 {print $4}' || true)"
    if [[ "$free_mb" =~ ^[0-9]+$ ]]; then
      if ((free_mb < 300)); then
        log_error "Insufficient free disk space on /: ${free_mb} MB available (minimum 300 MB required)."
        return 1
      elif ((free_mb < 1024)); then
        log_warn "Low free disk space on /: ${free_mb} MB available (recommended >= 1024 MB)."
      else
        log_info "Free disk space on /: ${free_mb} MB."
      fi
    fi
  fi

  # Check whether a graphical desktop session is installed (warn on Lite images)
  if command -v dpkg-query >/dev/null 2>&1; then
    local has_desktop=0
    local pkg status
    for pkg in lightdm wayfire labwc lxsession; do
      status="$(dpkg-query -W -f='${Status}\n' "$pkg" 2>/dev/null || true)"
      if [[ "$status" == "install ok installed" ]]; then
        has_desktop=1
        break
      fi
    done
    if [[ "$has_desktop" -eq 0 ]]; then
      log_warn "No graphical desktop session (lightdm/wayfire/labwc/lxsession) detected."
      log_warn "JoniBox Kiosk UI requires 'Raspberry Pi OS with desktop' (Bookworm)."
    fi
  fi

  return 0
}

validate_provisioning_token() {
  local work_dir="$1"
  local resp_file="$work_dir/validate_response.json"
  local http_code

  log_step "[2/7] Validating provisioning token with ${SERVER_URL}..."
  http_code="$(curl -sS -X POST \
    -H "Authorization: Bearer ${TOKEN}" \
    -H "Accept: application/json" \
    -o "$resp_file" \
    -w '%{http_code}' \
    "${SERVER_URL}/api/setup/validate")"

  if [[ "$http_code" == "401" ]]; then
    log_error "Provisioning token is invalid, expired, revoked, or has already been used."
    log_error "Please generate a new setup command in the JoniBox Cloud WebApp (/pair)."
    return 1
  fi
  if [[ "$http_code" == "503" ]]; then
    log_error "The Pi application bundle is currently unavailable on ${SERVER_URL} (HTTP 503)."
    return 1
  fi
  if [[ "$http_code" != "200" ]]; then
    log_error "Token validation failed with HTTP ${http_code}: $(cat "$resp_file" 2>/dev/null || true)"
    return 1
  fi

  VALIDATED_DEVICE_NAME="$(json_extract "$resp_file" "device_name")"
  VALIDATED_HOUSEHOLD_NAME="$(json_extract "$resp_file" "household_name")"
  VALIDATED_BUNDLE_SHA256="$(json_extract "$resp_file" "bundle_sha256" | tr '[:upper:]' '[:lower:]')"
  VALIDATED_BUNDLE_VERSION="$(json_extract "$resp_file" "bundle_version")"
  VALIDATED_SERVER_URL="$(json_extract "$resp_file" "server_url")"

  if [[ -z "$VALIDATED_BUNDLE_SHA256" ]]; then
    log_error "Server validation response did not contain a valid bundle_sha256."
    return 1
  fi

  log_info "Token valid for box '${VALIDATED_DEVICE_NAME}' (household: '${VALIDATED_HOUSEHOLD_NAME}')."
  log_info "Pi bundle version: ${VALIDATED_BUNDLE_VERSION:-unknown}."
  return 0
}

download_and_verify_bundle() {
  local work_dir="$1"
  local bundle_file="$work_dir/bundle.tar.gz"
  local stage_dir="$work_dir/stage"
  local http_code

  log_step "[3/7] Downloading and verifying JoniBox Pi application bundle..."
  http_code="$(curl -sS -L \
    -H "Authorization: Bearer ${TOKEN}" \
    -o "$bundle_file" \
    -w '%{http_code}' \
    "${SERVER_URL}/api/setup/bundle.tar.gz")"

  if [[ "$http_code" != "200" ]]; then
    log_error "Bundle download failed with HTTP ${http_code}."
    return 1
  fi

  local actual_sha256
  actual_sha256="$(compute_sha256 "$bundle_file")"
  if [[ "$actual_sha256" != "$VALIDATED_BUNDLE_SHA256" ]]; then
    log_error "Bundle SHA-256 checksum mismatch!"
    log_error "  Expected: ${VALIDATED_BUNDLE_SHA256}"
    log_error "  Actual:   ${actual_sha256}"
    return 1
  fi

  mkdir -p "$stage_dir"
  tar -xzf "$bundle_file" -C "$stage_dir"
  log_info "Bundle verified (SHA-256 OK) and extracted."
  return 0
}

run_system_install() {
  local work_dir="$1"
  local stage_dir="$work_dir/stage"
  local reboot_marker="$work_dir/needs_reboot"

  log_step "[4/7] Running system, package, app, and kiosk installation (jonibox-install.sh)..."
  if [[ ! -f "$stage_dir/jonibox-install.sh" ]]; then
    log_error "Extracted bundle does not contain jonibox-install.sh."
    return 1
  fi

  rm -f "$reboot_marker"
  run_root env \
    JONIBOX_USER="$TARGET_USER" \
    JONIBOX_DIR="$TARGET_DIR" \
    JONIBOX_CLOUD_URL="$SERVER_URL" \
    JONIBOX_DEVICE_NAME="$VALIDATED_DEVICE_NAME" \
    JONIBOX_REBOOT_MARKER="$reboot_marker" \
    bash "$stage_dir/jonibox-install.sh" --no-restart

  if [[ -f "$reboot_marker" ]]; then
    NEEDS_REBOOT=1
  else
    NEEDS_REBOOT=0
  fi

  # Record the installed bundle SHA-256 so Cloud OTA can detect newer builds accurately.
  if [[ -n "$VALIDATED_BUNDLE_SHA256" ]]; then
    local sha_marker="${TARGET_DIR}/.installed_bundle_sha256"
    printf '%s\n' "$VALIDATED_BUNDLE_SHA256" | run_root tee "$sha_marker" >/dev/null
    if [[ "${JONIBOX_NO_SUDO:-0}" != "1" ]]; then
      run_root chown "${TARGET_USER}:${TARGET_GROUP}" "$sha_marker"
    fi
    run_root chmod 0644 "$sha_marker"
  fi
  return 0
}

install_piper_tts() {
  if [[ "$SKIP_PIPER" -eq 1 ]]; then
    log_step "[5/7] Skipping Piper TTS installation (--skip-piper; espeak-ng fallback active)."
    return 0
  fi

  log_step "[5/7] Installing offline Piper TTS (voice: ${PIPER_VOICE})..."
  local piper_script="${TARGET_DIR}/scripts/setup_piper.sh"
  if [[ ! -f "$piper_script" ]]; then
    log_warn "Piper installer not found at ${piper_script}; continuing with espeak-ng/chime fallback."
    return 0
  fi

  if ! run_root env \
    JONIBOX_USER="$TARGET_USER" \
    JONIBOX_PIPER_DIR="${TARGET_DIR}/assets/piper" \
    bash "$piper_script" --voice "$PIPER_VOICE"; then
    log_warn "Piper TTS installation failed (network or download error). Continuing setup with espeak-ng/chime fallback."
    log_warn "You can install Piper later with: sudo JONIBOX_USER=${TARGET_USER} JONIBOX_PIPER_DIR=${TARGET_DIR}/assets/piper ${piper_script} --voice ${PIPER_VOICE}"
  fi
  return 0
}

claim_device_token() {
  local work_dir="$1"
  local resp_file="$work_dir/claim_response.json"
  local payload_file="$work_dir/claim_payload.json"
  local http_code

  log_step "[6/7] Detecting hardware ID and claiming device credentials..."

  python3 - "$payload_file" "$TARGET_DIR" <<'PYEOF'
import json
import sys

sys.path.insert(0, sys.argv[2])
from jonibox.cloud.cloud_client import SOFTWARE_VERSION
from jonibox.cloud.credentials import get_hardware_id

payload = {
    "hardware_id": get_hardware_id(),
    "software_version": SOFTWARE_VERSION,
}
with open(sys.argv[1], "w", encoding="utf-8") as handle:
    json.dump(payload, handle)
PYEOF

  http_code="$(curl -sS -X POST \
    -H "Authorization: Bearer ${TOKEN}" \
    -H "Content-Type: application/json" \
    -H "Accept: application/json" \
    --data-binary "@${payload_file}" \
    -o "$resp_file" \
    -w '%{http_code}' \
    "${SERVER_URL}/api/setup/claim")"

  if [[ "$http_code" != "200" ]]; then
    log_error "Device claim failed with HTTP ${http_code}: $(cat "$resp_file" 2>/dev/null || true)"
    return 1
  fi

  CLAIMED_DEVICE_ID="$(json_extract "$resp_file" "device_id")"
  CLAIMED_DEVICE_NAME="$(json_extract "$resp_file" "device_name")"
  CLAIMED_DEVICE_TOKEN="$(json_extract "$resp_file" "device_token")"
  CLAIMED_SERVER_URL="$(json_extract "$resp_file" "server_url")"

  if [[ -z "$CLAIMED_DEVICE_ID" || -z "$CLAIMED_DEVICE_TOKEN" ]]; then
    log_error "Server claim response was missing device_id or device_token."
    return 1
  fi

  # Prefer the reachable --server URL if server_url is empty or still the example placeholder
  local effective_server_url="$CLAIMED_SERVER_URL"
  if [[ -z "$effective_server_url" || "$effective_server_url" == "https://jonibox.example.com" ]]; then
    effective_server_url="$SERVER_URL"
  fi
  CLAIMED_SERVER_URL="$effective_server_url"

  local creds_path="${TARGET_DIR}/device_credentials.json"
  run_as_target_user env \
    JB_DEVICE_ID="$CLAIMED_DEVICE_ID" \
    JB_DEVICE_TOKEN="$CLAIMED_DEVICE_TOKEN" \
    JB_SERVER_URL="$CLAIMED_SERVER_URL" \
    python3 - "$creds_path" "$TARGET_DIR" <<'PYEOF'
import os
import sys

sys.path.insert(0, sys.argv[2])
from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials

store = CredentialsStore(path=sys.argv[1])
creds = DeviceCredentials(
    device_id=os.environ["JB_DEVICE_ID"],
    device_token=os.environ["JB_DEVICE_TOKEN"],
    server_url=os.environ["JB_SERVER_URL"],
)
if not store.save(creds):
    sys.exit(1)
PYEOF

  if [[ "${JONIBOX_NO_SUDO:-0}" != "1" ]]; then
    run_root chown "${TARGET_USER}:${TARGET_GROUP}" "$creds_path"
  fi
  run_root chmod 0600 "$creds_path"

  log_info "Device paired successfully (device_id=${CLAIMED_DEVICE_ID}) and credentials saved with chmod 0600."
  return 0
}

finalize_and_reboot() {
  log_step "[7/7] JoniBox setup complete!"
  echo "    ------------------------------------------------------------"
  echo "    Box Name:     ${CLAIMED_DEVICE_NAME:-$VALIDATED_DEVICE_NAME}"
  echo "    Household:    ${VALIDATED_HOUSEHOLD_NAME:-n/a}"
  echo "    Device ID:    ${CLAIMED_DEVICE_ID}"
  echo "    Server URL:   ${CLAIMED_SERVER_URL:-$SERVER_URL}"
  echo "    Install Dir:  ${TARGET_DIR}"
  echo "    Service Logs: journalctl -u jonibox.service -f"
  echo "    ------------------------------------------------------------"

  if [[ "$NEEDS_REBOOT" -eq 0 ]]; then
    log_info "No reboot required. Starting jonibox.service now..."
    run_root systemctl restart jonibox.service
    log_info "jonibox.service started! Your JoniBox will connect to the cloud shortly."
    return 0
  fi

  if [[ "$NO_REBOOT" -eq 1 ]]; then
    echo ""
    echo "    REBOOT REQUIRED (--no-reboot set). Please reboot manually to enter Kiosk Mode:"
    echo "      sudo reboot"
    return 0
  fi

  echo ""
  echo "    Rebooting in 10 seconds to activate Kiosk Mode & hardware settings (press Ctrl+C to cancel)..."
  local sec
  for sec in 10 9 8 7 6 5 4 3 2 1; do
    printf '\r    Rebooting in %2d second(s)... ' "$sec"
    sleep 1
  done
  echo ""
  run_root systemctl reboot
}

main() {
  parse_args "$@"

  local tmp_dir
  tmp_dir="$(mktemp -d)"
  trap 'rm -rf "$tmp_dir"' EXIT

  check_preflight
  validate_provisioning_token "$tmp_dir"
  download_and_verify_bundle "$tmp_dir"
  run_system_install "$tmp_dir"
  install_piper_tts
  claim_device_token "$tmp_dir"
  finalize_and_reboot
}

if [[ "${JONIBOX_BOOTSTRAP_SOURCE_ONLY:-0}" != "1" ]]; then
  main "$@"
fi
