#!/usr/bin/env bash
# Idempotent Raspberry Pi OS (Debian 12 Bookworm) provisioning & kiosk setup script for JukePI.
set -euo pipefail

NEEDS_REBOOT=0
FILE_WAS_UPDATED=0
SERVICE_CHANGED=0
PLYMOUTH_CHANGED=0

run_root() {
  if [[ "$(id -u)" -eq 0 ]] || [[ "${JUKEPI_NO_SUDO:-0}" == "1" ]]; then
    "$@"
  else
    sudo "$@"
  fi
}

run_as_jukepi() {
  local target_user="${JUKEPI_USER:-jukepi}"
  if [[ "$(id -un)" == "$target_user" ]] || [[ "${JUKEPI_NO_SUDO:-0}" == "1" ]]; then
    "$@"
  else
    run_root sudo -u "$target_user" "$@"
  fi
}

backup_once_if_missing() {
  local target_file="$1"
  local backup_file="${target_file}.bak.jukepi"
  if [[ -f "$target_file" ]] && ! run_root test -e "$backup_file"; then
    run_root cp -a "$target_file" "$backup_file"
  fi
}

write_file_if_changed() {
  local dest_path="$1"
  local chmod_mode="${2:-0644}"
  local owner_group="${3:-}"
  local tmp_file
  tmp_file="$(mktemp)"
  cat > "$tmp_file"

  if run_root test -f "$dest_path" && run_root cmp -s "$tmp_file" "$dest_path"; then
    rm -f "$tmp_file"
    FILE_WAS_UPDATED=0
    return 0
  fi

  run_root mkdir -p "$(dirname "$dest_path")"
  run_root install -m "$chmod_mode" "$tmp_file" "$dest_path"
  if [[ -n "$owner_group" ]] && [[ "${JUKEPI_NO_SUDO:-0}" != "1" ]]; then
    run_root chown "$owner_group" "$dest_path"
  fi
  rm -f "$tmp_file"
  FILE_WAS_UPDATED=1
  return 0
}

ensure_boot_dtparam() {
  local config_file="$1"
  local param_name="$2"
  local param_value="$3"

  if grep -qE "^[[:space:]]*dtparam=${param_name}=${param_value}([[:space:]]*(#.*)?)?$" "$config_file"; then
    return 0
  fi
  backup_once_if_missing "$config_file"
  if grep -qE "^[[:space:]]*#?[[:space:]]*dtparam=${param_name}=" "$config_file"; then
    run_root sed -i -E "s|^[[:space:]]*#?[[:space:]]*dtparam=${param_name}=.*|dtparam=${param_name}=${param_value}|" "$config_file"
  else
    printf '\ndtparam=%s=%s\n' "$param_name" "$param_value" | run_root tee -a "$config_file" >/dev/null
  fi
  NEEDS_REBOOT=1
}

ensure_boot_kv() {
  local config_file="$1"
  local key="$2"
  local value="$3"

  if grep -qE "^${key}=${value}([[:space:]]|$|#)" "$config_file"; then
    return 0
  fi
  backup_once_if_missing "$config_file"
  if grep -qE "^#?${key}=" "$config_file"; then
    run_root sed -i -E "s|^#?${key}=.*|${key}=${value}|" "$config_file"
  else
    printf '\n%s=%s\n' "$key" "$value" | run_root tee -a "$config_file" >/dev/null
  fi
  NEEDS_REBOOT=1
}

ensure_silent_cmdline() {
  local cmdline_file="$1"
  local current_line=""
  if [[ -f "$cmdline_file" ]]; then
    current_line="$(tr '\r\n' '  ' < "$cmdline_file" | awk '{$1=$1; print}')"
  fi

  local -a old_tokens=()
  if [[ -n "$current_line" ]]; then
    read -r -a old_tokens <<< "$current_line"
  fi

  local -a new_tokens=()
  local has_console_tty3=0
  local has_quiet=0
  local has_splash=0
  local has_loglevel=0
  local has_logo_nologo=0
  local has_vt_cursor=0
  local has_plymouth_ignore=0

  local tok
  for tok in "${old_tokens[@]}"; do
    case "$tok" in
      console=tty[0-9]*)
        if [[ "$has_console_tty3" -eq 0 ]]; then
          new_tokens+=("console=tty3")
          has_console_tty3=1
        fi
        ;;
      quiet)
        if [[ "$has_quiet" -eq 0 ]]; then
          new_tokens+=("quiet")
          has_quiet=1
        fi
        ;;
      splash)
        if [[ "$has_splash" -eq 0 ]]; then
          new_tokens+=("splash")
          has_splash=1
        fi
        ;;
      loglevel=*)
        if [[ "$has_loglevel" -eq 0 ]]; then
          new_tokens+=("loglevel=3")
          has_loglevel=1
        fi
        ;;
      logo.nologo)
        if [[ "$has_logo_nologo" -eq 0 ]]; then
          new_tokens+=("logo.nologo")
          has_logo_nologo=1
        fi
        ;;
      vt.global_cursor_default=*)
        if [[ "$has_vt_cursor" -eq 0 ]]; then
          new_tokens+=("vt.global_cursor_default=0")
          has_vt_cursor=1
        fi
        ;;
      plymouth.ignore-serial-consoles)
        if [[ "$has_plymouth_ignore" -eq 0 ]]; then
          new_tokens+=("plymouth.ignore-serial-consoles")
          has_plymouth_ignore=1
        fi
        ;;
      *)
        new_tokens+=("$tok")
        ;;
    esac
  done

  [[ "$has_console_tty3" -eq 0 ]] && new_tokens+=("console=tty3")
  [[ "$has_quiet" -eq 0 ]] && new_tokens+=("quiet")
  [[ "$has_splash" -eq 0 ]] && new_tokens+=("splash")
  [[ "$has_loglevel" -eq 0 ]] && new_tokens+=("loglevel=3")
  [[ "$has_logo_nologo" -eq 0 ]] && new_tokens+=("logo.nologo")
  [[ "$has_vt_cursor" -eq 0 ]] && new_tokens+=("vt.global_cursor_default=0")
  [[ "$has_plymouth_ignore" -eq 0 ]] && new_tokens+=("plymouth.ignore-serial-consoles")

  local new_line="${new_tokens[*]}"
  if [[ -f "$cmdline_file" ]] && [[ "$current_line" == "$new_line" ]] && [[ "$(wc -l < "$cmdline_file")" -le 1 ]]; then
    return 0
  fi

  backup_once_if_missing "$cmdline_file"
  printf '%s\n' "$new_line" | run_root tee "$cmdline_file" >/dev/null
  NEEDS_REBOOT=1
}

ensure_wayfire_kiosk_config() {
  local wayfire_ini="$1"
  local owner_group="${2:-}"
  local tmp_rendered
  tmp_rendered="$(mktemp)"

  if [[ -f "$wayfire_ini" ]]; then
    awk '
      BEGIN {
        in_autostart = 0
        saw_autostart = 0
        seen_wf_shell = 0
        seen_autostart0 = 0
      }
      /^\[autostart\][[:space:]]*$/ {
        in_autostart = 1
        saw_autostart = 1
        print $0
        next
      }
      /^\[.*\][[:space:]]*$/ {
        if (in_autostart == 1) {
          if (seen_wf_shell == 0) print "autostart_wf_shell = false"
          if (seen_autostart0 == 0) print "autostart0 = true"
          in_autostart = 0
        }
        print $0
        next
      }
      {
        if (in_autostart == 1) {
          if ($0 ~ /^[[:space:]]*autostart_wf_shell[[:space:]]*=/) {
            print "autostart_wf_shell = false"
            seen_wf_shell = 1
            next
          }
          if ($0 ~ /^[[:space:]]*autostart0[[:space:]]*=/) {
            print "autostart0 = true"
            seen_autostart0 = 1
            next
          }
        }
        print $0
      }
      END {
        if (in_autostart == 1) {
          if (seen_wf_shell == 0) print "autostart_wf_shell = false"
          if (seen_autostart0 == 0) print "autostart0 = true"
        } else if (saw_autostart == 0) {
          if (NR > 0) print ""
          print "[autostart]"
          print "autostart_wf_shell = false"
          print "autostart0 = true"
        }
      }
    ' "$wayfire_ini" > "$tmp_rendered"
  else
    cat > "$tmp_rendered" <<'EOF'
[autostart]
autostart_wf_shell = false
autostart0 = true
EOF
  fi

  write_file_if_changed "$wayfire_ini" "0644" "$owner_group" < "$tmp_rendered"
  rm -f "$tmp_rendered"
}

apply_jukepi_config_overrides() {
  local config_file="$1"
  local cloud_url="${2:-}"
  local device_name="${3:-}"
  local app_dir="${4:-/home/jukepi/bin}"
  local config_is_new="${5:-0}"

  if [[ ! -f "$config_file" ]]; then
    return 0
  fi

  if [[ -z "$cloud_url" && -z "$device_name" && "$config_is_new" -ne 1 ]]; then
    return 0
  fi

  if ! command -v jq >/dev/null 2>&1; then
    return 0
  fi

  local tmp_cfg
  tmp_cfg="$(mktemp)"
  run_root cp "$config_file" "$tmp_cfg"

  local default_piper="${app_dir%/}/assets/piper/de_DE-thorsten-medium.onnx"
  jq \
    --arg url "${cloud_url}" \
    --arg name "${device_name}" \
    --arg piper "${default_piper}" \
    --arg is_new "${config_is_new}" \
    '
      (if ($url | gsub("^\\s+|\\s+$"; "")) != "" then .cloud = ((.cloud // {}) + {server_url: ($url | gsub("^\\s+|\\s+$"; "") | sub("/+$"; ""))}) else . end)
      | (if ($name | gsub("^\\s+|\\s+$"; "")) != "" then .device_name = ($name | gsub("^\\s+|\\s+$"; "")) else . end)
      | (if $is_new == "1" then .announcement = ((.announcement // {}) + {piper_model: $piper}) else . end)
    ' "$tmp_cfg" > "${tmp_cfg}.out"
  mv "${tmp_cfg}.out" "$tmp_cfg"

  if ! run_root cmp -s "$tmp_cfg" "$config_file"; then
    run_root install -m 0644 "$tmp_cfg" "$config_file"
  fi
  rm -f "$tmp_cfg"
}

write_reboot_marker() {
  local marker_path="${1:-}"
  local needs_reboot="${2:-0}"
  if [[ -n "$marker_path" && "$needs_reboot" -eq 1 ]]; then
    mkdir -p "$(dirname "$marker_path")"
    printf '1\n' > "$marker_path"
  fi
}

if [[ "${JUKEPI_SOURCE_HELPERS_ONLY:-0}" == "1" ]]; then
  return 0 2>/dev/null || exit 0
fi

KIOSK_ONLY=0
FORCE_PACKAGES=0
NO_RESTART=0
WITH_SPOTIFY=0

while (($# > 0)); do
  case "$1" in
    --kiosk-only|--skip-packages)
      KIOSK_ONLY=1
      ;;
    --force-packages)
      FORCE_PACKAGES=1
      ;;
    --no-restart)
      NO_RESTART=1
      ;;
    --with-spotify)
      WITH_SPOTIFY=1
      ;;
    -h|--help)
      cat <<'USAGE'
Usage: ./jukepi-install.sh [OPTIONS]

Idempotent Raspberry Pi OS (Debian 12 Bookworm) provisioning script for JukePI.

Options:
  --kiosk-only, --skip-packages  Skip apt package checks/installs
  --force-packages               Force apt-get update/install
  --no-restart                   Do not restart jukepi.service at the end
  --with-spotify                 Install optional go-librespot daemon for Spotify tiles (off by default)
  -h, --help                     Show this help message and exit
USAGE
      exit 0
      ;;
    *)
      echo "ERROR: Unknown option '$1'. Run with --help for usage." >&2
      exit 1
      ;;
  esac
  shift
done

RAW_USER="${JUKEPI_USER:-${SUDO_USER:-jukepi}}"
if [[ "$RAW_USER" == "root" ]]; then
  RAW_USER="jukepi"
fi
JUKEPI_USER="$RAW_USER"

if ! id "$JUKEPI_USER" >/dev/null 2>&1; then
  echo "ERROR: Target user '$JUKEPI_USER' does not exist. Create the user or set JUKEPI_USER." >&2
  exit 1
fi

JUKEPI_UID="$(id -u "$JUKEPI_USER")"
JUKEPI_GROUP="$(id -gn "$JUKEPI_USER")"
JUKEPI_USER_HOME="$(getent passwd "$JUKEPI_USER" 2>/dev/null | cut -d: -f6 || true)"
[[ -z "$JUKEPI_USER_HOME" || "$JUKEPI_USER_HOME" == "/" ]] && JUKEPI_USER_HOME="/home/${JUKEPI_USER}"
APP_DIR="${JUKEPI_APP_DIR:-/opt/jukepi}"
DATA_DIR="${JUKEPI_DATA_DIR:-/var/lib/jukepi}"
SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

# ---------------------------------------------------------------------------
# [1/7] System packages via apt (zero Python dependencies)
# ---------------------------------------------------------------------------
if [[ "$KIOSK_ONLY" -eq 1 ]]; then
  echo "==> [1/7] Skipping system package installation (--kiosk-only)."
else
  echo "==> [1/7] Checking required system packages via apt..."
  APT_PACKAGES=(
    mpv
    ffmpeg
    jq
    fonts-noto-color-emoji
    fonts-dejavu-core
    libfontconfig1
    libice6
    libsm6
    libx11-6
    pipewire
    pipewire-pulse
    wireplumber
    wlopm
    wlr-randr
    x11-xserver-utils
    wireless-tools
    plymouth
    plymouth-themes
  )
  OPTIONAL_APT_PACKAGES=(
    plymouth-label
    unclutter
    espeak-ng
    libttspico-utils
  )
  MISSING_APT=()
  for pkg in "${APT_PACKAGES[@]}"; do
    STATUS="$(dpkg-query -W -f='${Status}\n' "$pkg" 2>/dev/null || true)"
    if [[ "$STATUS" != "install ok installed" ]]; then
      MISSING_APT+=("$pkg")
    fi
  done

  if [[ "$FORCE_PACKAGES" -eq 1 || ${#MISSING_APT[@]} -gt 0 ]]; then
    echo "    Installing apt packages (${MISSING_APT[*]:-forced})..."
    run_root env DEBIAN_FRONTEND=noninteractive apt-get update
    if [[ "$FORCE_PACKAGES" -eq 1 ]]; then
      run_root env DEBIAN_FRONTEND=noninteractive apt-get install -y "${APT_PACKAGES[@]}"
    else
      run_root env DEBIAN_FRONTEND=noninteractive apt-get install -y "${MISSING_APT[@]}"
    fi
    for opt_pkg in "${OPTIONAL_APT_PACKAGES[@]}"; do
      OPT_STATUS="$(dpkg-query -W -f='${Status}\n' "$opt_pkg" 2>/dev/null || true)"
      if [[ "$OPT_STATUS" != "install ok installed" ]]; then
        run_root env DEBIAN_FRONTEND=noninteractive apt-get install -y "$opt_pkg" || true
      fi
    done
  else
    echo "    All required apt packages are already installed."
  fi
fi

# ---------------------------------------------------------------------------
# [2/7] Hardware interfaces (SPI/Audio) & user groups
# ---------------------------------------------------------------------------
echo "==> [2/7] Checking SPI/audio hardware interfaces and user groups..."
BOOT_CONFIG=""
for candidate in /boot/firmware/config.txt /boot/config.txt; do
  if [[ -f "$candidate" ]]; then
    BOOT_CONFIG="$candidate"
    break
  fi
done

if [[ ! -e /dev/spidev0.0 ]] && command -v raspi-config >/dev/null 2>&1; then
  run_root raspi-config nonint do_spi 0 || true
  NEEDS_REBOOT=1
fi

if [[ -n "$BOOT_CONFIG" ]]; then
  ensure_boot_dtparam "$BOOT_CONFIG" "spi" "on"
  ensure_boot_dtparam "$BOOT_CONFIG" "audio" "on"
fi

TARGET_GROUPS=(spi gpio audio input video render netdev tty dialout)
CURRENT_GROUPS=" $(id -nG "$JUKEPI_USER") "
MISSING_GROUPS=()
for grp in "${TARGET_GROUPS[@]}"; do
  if getent group "$grp" >/dev/null 2>&1; then
    if [[ "$CURRENT_GROUPS" != *" $grp "* ]]; then
      MISSING_GROUPS+=("$grp")
    fi
  fi
done

if ((${#MISSING_GROUPS[@]} > 0)); then
  JOINED_GROUPS="$(IFS=,; echo "${MISSING_GROUPS[*]}")"
  echo "    Adding '$JUKEPI_USER' to groups: $JOINED_GROUPS"
  run_root usermod -aG "$JOINED_GROUPS" "$JUKEPI_USER"
  NEEDS_REBOOT=1
else
  echo "    User '$JUKEPI_USER' already belongs to all required groups."
fi

echo "    Configuring USB RFID udev rules (/etc/udev/rules.d/99-jukepi-rfid.rules)..."
write_file_if_changed /etc/udev/rules.d/99-jukepi-rfid.rules "0644" "root:root" <<'EOF'
# JukePI USB RFID reader permissions (HID input events & USB-Serial adapters)
SUBSYSTEM=="input", KERNEL=="event*", ATTRS{bInterfaceClass}=="03", GROUP="input", MODE="0660"
SUBSYSTEM=="tty", KERNEL=="ttyUSB*", GROUP="dialout", MODE="0660"
SUBSYSTEM=="tty", KERNEL=="ttyACM*", GROUP="dialout", MODE="0660"
EOF

if command -v udevadm >/dev/null 2>&1; then
  run_root udevadm control --reload-rules || true
  run_root udevadm trigger --subsystem-match=input --subsystem-match=tty || true
fi

# ---------------------------------------------------------------------------
# [3/7] Directories (/opt/jukepi + /var/lib/jukepi), config.json & sudoers
# ---------------------------------------------------------------------------
echo "==> [3/7] Preparing FHS directories ($APP_DIR, $DATA_DIR), binary, config.json, and sudoers..."
run_root mkdir -p "$DATA_DIR/music" "$DATA_DIR/alarms" "$APP_DIR" "$APP_DIR/assets" "$APP_DIR/assets/piper" "$APP_DIR/scripts"
run_root chmod 0755 "$DATA_DIR" "$DATA_DIR/music" "$DATA_DIR/alarms" "$APP_DIR"

if [[ "$SCRIPT_DIR" != "$APP_DIR" ]]; then
  if [[ -d "$SCRIPT_DIR/bin" ]]; then
    PRESERVE_TMP="$(mktemp -d)"
    for cfg_name in config.json alarms.json device_credentials.json .installed_bundle_sha256; do
      [[ -f "$APP_DIR/$cfg_name" ]] && run_root cp -a "$APP_DIR/$cfg_name" "$PRESERVE_TMP/$cfg_name"
    done
    [[ -d "$APP_DIR/assets" ]] && run_root cp -a "$APP_DIR/assets" "$PRESERVE_TMP/assets"
    [[ -d "$APP_DIR/spotify" ]] && run_root cp -a "$APP_DIR/spotify" "$PRESERVE_TMP/spotify"

    run_root rm -rf "$APP_DIR"
    run_root cp -a "$SCRIPT_DIR/bin" "$APP_DIR"

    if [[ -d "$PRESERVE_TMP/assets" ]]; then
      run_root mkdir -p "$APP_DIR/assets"
      for existing_asset in "$PRESERVE_TMP"/assets/*; do
        [[ -e "$existing_asset" ]] && run_root cp -a "$existing_asset" "$APP_DIR/assets/"
      done
    fi
    if [[ -d "$PRESERVE_TMP/spotify" ]]; then
      run_root cp -a "$PRESERVE_TMP/spotify" "$APP_DIR/spotify"
      run_root chmod 0700 "$APP_DIR/spotify"
    fi
    for cfg_name in config.json alarms.json device_credentials.json .installed_bundle_sha256; do
      [[ -f "$PRESERVE_TMP/$cfg_name" ]] && run_root cp -a "$PRESERVE_TMP/$cfg_name" "$APP_DIR/$cfg_name"
    done
    rm -rf "$PRESERVE_TMP"
  elif [[ -d "$SCRIPT_DIR/assets" ]]; then
    run_root cp -r "$SCRIPT_DIR/assets/." "$APP_DIR/assets/"
  fi

  if [[ -d "$SCRIPT_DIR/alarms" ]]; then
    run_root cp -rn "$SCRIPT_DIR/alarms/." "$DATA_DIR/alarms/" 2>/dev/null || run_root cp -r "$SCRIPT_DIR/alarms/." "$DATA_DIR/alarms/"
  fi

  if [[ -d "$SCRIPT_DIR/scripts" ]]; then
    run_root mkdir -p "$APP_DIR/scripts"
    run_root cp -r "$SCRIPT_DIR/scripts/." "$APP_DIR/scripts/"
  fi
fi

# Clean up any legacy home-directory assets, config, or Python folders
for legacy_path in \
  "$JUKEPI_USER_HOME/assets" \
  "$JUKEPI_USER_HOME/bin" \
  "$JUKEPI_USER_HOME/jukepi"; do
  [[ -d "$legacy_path" && "$legacy_path" != "$APP_DIR" ]] && run_root rm -rf "$legacy_path"
done
if [[ -f "$JUKEPI_USER_HOME/config.json" && ! -f "$APP_DIR/config.json" ]]; then
  run_root mv "$JUKEPI_USER_HOME/config.json" "$APP_DIR/config.json"
fi
if [[ -f "$JUKEPI_USER_HOME/device_credentials.json" && ! -f "$APP_DIR/device_credentials.json" ]]; then
  run_root mv "$JUKEPI_USER_HOME/device_credentials.json" "$APP_DIR/device_credentials.json"
fi
if [[ -f "$JUKEPI_USER_HOME/alarms.json" && ! -f "$APP_DIR/alarms.json" ]]; then
  run_root mv "$JUKEPI_USER_HOME/alarms.json" "$APP_DIR/alarms.json"
fi
if [[ -d "$JUKEPI_USER_HOME/Alarms" && "$JUKEPI_USER_HOME/Alarms" != "$DATA_DIR/alarms" ]]; then
  run_root cp -rn "$JUKEPI_USER_HOME/Alarms/." "$DATA_DIR/alarms/" 2>/dev/null || true
  run_root rm -rf "$JUKEPI_USER_HOME/Alarms"
fi

CONFIG_WAS_CREATED=0
APP_CONFIG_FILE="$APP_DIR/config.json"
if [[ ! -f "$APP_CONFIG_FILE" ]]; then
  CONFIG_WAS_CREATED=1
  if [[ -f "$SCRIPT_DIR/config.json" ]]; then
    run_root cp "$SCRIPT_DIR/config.json" "$APP_CONFIG_FILE"
  else
    run_root tee "$APP_CONFIG_FILE" >/dev/null <<EOF
{
  "version": 1,
  "device_name": "JukePI",
  "volume": {
    "max_hardware_limit": 60,
    "current_virtual_volume": 40,
    "startup_volume": 35
  },
  "playback": {
    "grace_period_seconds": 10,
    "seek_step_seconds": 15
  },
  "display": {
    "idle_timeout_seconds": 300,
    "sleep_mode_enabled": true,
    "day_mascot_start": "08:00",
    "day_mascot_end": "17:00",
    "ambient_ui_enabled": true
  },
  "usage_limits": {
    "enabled": false,
    "morning_start": "07:00",
    "evening_end": "20:00",
    "weekend_morning_start": "08:00",
    "weekend_evening_end": "21:00"
  },
  "cloud": {
    "server_url": "https://jukepi.example.com",
    "heartbeat_interval_seconds": 30,
    "max_download_rate_kbps": 0,
    "min_free_disk_mb": 500
  },
  "radio": {
    "enabled": true,
    "reconnect_attempts": 3,
    "reconnect_delay_seconds": 3,
    "connect_timeout_seconds": 10
  },
  "announcement": {
    "enabled": true,
    "min_volume": 60,
    "chime_enabled": true,
    "display_hold_seconds": 6,
    "tts_engine": "chime_only",
    "piper_model": "${APP_DIR}/assets/piper/de_DE-thorsten-medium.onnx",
    "piper_length_scale": 1.0
  },
  "audio_normalization": {
    "enabled": true,
    "mode": "album",
    "target_lufs": -18.0,
    "preamp_db": 0.0,
    "untagged_fallback_db": -3.0,
    "radio_leveling_enabled": true,
    "radio_gain_db": -4.0,
    "prevent_clipping": true
  }
}
EOF
  fi
fi

apply_jukepi_config_overrides \
  "$APP_CONFIG_FILE" \
  "${JUKEPI_CLOUD_URL:-}" \
  "${JUKEPI_DEVICE_NAME:-}" \
  "$APP_DIR" \
  "$CONFIG_WAS_CREATED"

for path in "$APP_DIR" "$DATA_DIR"; do
  if [[ -e "$path" ]]; then
    run_root chown -R "$JUKEPI_USER:$JUKEPI_GROUP" "$path"
  fi
done
if [[ -f "$APP_DIR/JukePI.Pi" ]]; then
  run_root chmod +x "$APP_DIR/JukePI.Pi"
  run_root ln -sfn "$APP_DIR/JukePI.Pi" /usr/local/bin/jukepi
fi
if [[ -f "$APP_DIR/scripts/setup_piper.sh" ]]; then
  run_root chmod +x "$APP_DIR/scripts/setup_piper.sh"
fi
if [[ -f "$APP_DIR/scripts/uninstall.sh" ]]; then
  run_root chmod +x "$APP_DIR/scripts/uninstall.sh"
  run_root ln -sfn "$APP_DIR/scripts/uninstall.sh" "$APP_DIR/uninstall.sh"
fi
if [[ -d "$APP_DIR/scripts/ota-migrations" ]]; then
  run_root find "$APP_DIR/scripts/ota-migrations" -maxdepth 1 -type f -name '*.sh' -exec chmod 0755 {} +
fi

OTA_HELPER_PATH="/usr/local/sbin/jukepi-run-ota-migration"
OTA_HELPER_TMP="$(mktemp)"
cat > "$OTA_HELPER_TMP" <<EOF
#!/usr/bin/env bash
set -euo pipefail

APP_DIR="${APP_DIR}"
DATA_DIR="${DATA_DIR}"
JUKEPI_USER="${JUKEPI_USER}"

if [[ "\$#" -ne 1 ]]; then
  echo "ERROR: Expected exactly one argument (--check or NNN_<name>.sh)." >&2
  exit 2
fi

ARG="\$1"
if [[ "\$ARG" == "--check" ]]; then
  exit 0
fi

if [[ ! "\$ARG" =~ ^[0-9]{3}_[A-Za-z0-9._-]+\\.sh\$ ]]; then
  echo "ERROR: Invalid OTA migration script name '\$ARG'." >&2
  exit 2
fi

MIGRATIONS_DIR="\${APP_DIR}/scripts/ota-migrations"
TARGET_SCRIPT="\${MIGRATIONS_DIR}/\${ARG}"

if [[ -L "\$TARGET_SCRIPT" || ! -f "\$TARGET_SCRIPT" ]]; then
  echo "ERROR: OTA migration script missing or invalid: \${TARGET_SCRIPT}" >&2
  exit 2
fi

export JUKEPI_APP_DIR="\$APP_DIR"
export JUKEPI_DATA_DIR="\$DATA_DIR"
export JUKEPI_CONFIG_PATH="\${APP_DIR}/config.json"
export JUKEPI_USER="\$JUKEPI_USER"
export JUKEPI_IS_PRIVILEGED="1"

exec /usr/bin/env bash "\$TARGET_SCRIPT"
EOF
if ! run_root test -f "$OTA_HELPER_PATH" || ! run_root cmp -s "$OTA_HELPER_TMP" "$OTA_HELPER_PATH"; then
  run_root mkdir -p "$(dirname "$OTA_HELPER_PATH")"
  run_root install -m 0755 "$OTA_HELPER_TMP" "$OTA_HELPER_PATH"
  if [[ "${JUKEPI_NO_SUDO:-0}" != "1" ]]; then
    run_root chown root:root "$OTA_HELPER_PATH"
  fi
  echo "    Installed ${OTA_HELPER_PATH}."
else
  echo "    ${OTA_HELPER_PATH} is already up to date."
fi
rm -f "$OTA_HELPER_TMP"

SUDOERS_TMP="$(mktemp)"
cat > "$SUDOERS_TMP" <<EOF
${JUKEPI_USER} ALL=(ALL) NOPASSWD: /usr/bin/systemctl reboot, /usr/bin/systemctl poweroff, /usr/bin/systemctl restart jukepi.service, ${OTA_HELPER_PATH} --check, ${OTA_HELPER_PATH} [0-9][0-9][0-9]_*.sh
EOF
if ! run_root test -f /etc/sudoers.d/jukepi || ! run_root cmp -s "$SUDOERS_TMP" /etc/sudoers.d/jukepi; then
  if command -v visudo >/dev/null 2>&1; then
    run_root visudo -cf "$SUDOERS_TMP"
  fi
  run_root install -m 0440 "$SUDOERS_TMP" /etc/sudoers.d/jukepi
  run_root chown root:root /etc/sudoers.d/jukepi
  echo "    Installed /etc/sudoers.d/jukepi."
else
  echo "    /etc/sudoers.d/jukepi is already up to date."
fi
rm -f "$SUDOERS_TMP"

if [[ "$WITH_SPOTIFY" -eq 1 ]]; then
  echo "==> [3b] Installing optional go-librespot daemon (--with-spotify)..."
  GO_LIBRESPOT_VERSION="${GO_LIBRESPOT_VERSION:-v0.6.2}"
  GO_LIBRESPOT_SHA256="${GO_LIBRESPOT_SHA256:-}"
  ARCH="$(uname -m)"
  case "$ARCH" in
    aarch64|arm64)
      GO_LIBRESPOT_ASSET="go-librespot_linux_arm64.tar.gz"
      ;;
    armv7l|armv6l)
      GO_LIBRESPOT_ASSET="go-librespot_linux_armv6_rpi.tar.gz"
      ;;
    x86_64|amd64)
      GO_LIBRESPOT_ASSET="go-librespot_linux_x86_64.tar.gz"
      ;;
    *)
      echo "ERROR: Unsupported architecture '$ARCH' for go-librespot." >&2
      exit 1
      ;;
  esac

  SPOTIFY_DIR="${APP_DIR}/spotify"
  run_root mkdir -p "$SPOTIFY_DIR"
  run_root chmod 0700 "$SPOTIFY_DIR"
  run_root chown "${JUKEPI_USER}:${JUKEPI_GROUP}" "$SPOTIFY_DIR"

  if [[ ! -x /usr/local/bin/go-librespot ]] || [[ "${FORCE_PACKAGES}" -eq 1 ]]; then
    GL_TMP="$(mktemp -d)"
    GL_URL="https://github.com/devgianlu/go-librespot/releases/download/${GO_LIBRESPOT_VERSION}/${GO_LIBRESPOT_ASSET}"
    echo "    Downloading ${GL_URL}..."
    curl -fsSL "$GL_URL" -o "$GL_TMP/${GO_LIBRESPOT_ASSET}"
    if [[ -n "$GO_LIBRESPOT_SHA256" ]]; then
      echo "${GO_LIBRESPOT_SHA256}  ${GL_TMP}/${GO_LIBRESPOT_ASSET}" | sha256sum -c -
    fi
    tar -xzf "$GL_TMP/${GO_LIBRESPOT_ASSET}" -C "$GL_TMP"
    GL_BIN="$(find "$GL_TMP" -maxdepth 2 -type f -name 'go-librespot' | head -n 1)"
    if [[ -z "$GL_BIN" ]]; then
      rm -rf "$GL_TMP"
      echo "ERROR: go-librespot binary not found inside archive." >&2
      exit 1
    fi
    run_root install -m 0755 "$GL_BIN" /usr/local/bin/go-librespot
    rm -rf "$GL_TMP"
    echo "    Installed /usr/local/bin/go-librespot (${GO_LIBRESPOT_VERSION})."
  else
    echo "    /usr/local/bin/go-librespot is already installed."
  fi
fi

# ---------------------------------------------------------------------------
# [4/7] Silent Boot Configuration (config.txt & cmdline.txt)
# ---------------------------------------------------------------------------
echo "==> [4/7] Configuring silent boot in config.txt and cmdline.txt..."
if [[ -n "$BOOT_CONFIG" ]]; then
  ensure_boot_kv "$BOOT_CONFIG" "disable_splash" "1"
  ensure_boot_kv "$BOOT_CONFIG" "avoid_warnings" "1"
fi

BOOT_CMDLINE=""
for candidate in /boot/firmware/cmdline.txt /boot/cmdline.txt; do
  if [[ -f "$candidate" ]]; then
    BOOT_CMDLINE="$candidate"
    break
  fi
done

if [[ -n "$BOOT_CMDLINE" ]]; then
  ensure_silent_cmdline "$BOOT_CMDLINE"
fi

if command -v systemctl >/dev/null 2>&1; then
  if systemctl is-enabled getty@tty1.service >/dev/null 2>&1; then
    echo "    Disabling getty@tty1.service to suppress login prompt..."
    run_root systemctl disable getty@tty1.service
    NEEDS_REBOOT=1
  fi
fi

# ---------------------------------------------------------------------------
# [5/7] Custom Plymouth Boot Splash Theme (jukepi)
# ---------------------------------------------------------------------------
echo "==> [5/7] Configuring custom Plymouth boot splash theme (jukepi)..."
PLYMOUTH_THEME_DIR="/usr/share/plymouth/themes/jukepi"
run_root mkdir -p "$PLYMOUTH_THEME_DIR"

SPLASH_SOURCE="$APP_DIR/assets/splash-screen.jpg"
THEME_SPLASH="$PLYMOUTH_THEME_DIR/splash.png"

if [[ -f "$SPLASH_SOURCE" ]]; then
  TMP_SPLASH="$(mktemp --suffix=.png 2>/dev/null || mktemp)"
  if command -v ffmpeg >/dev/null 2>&1; then
    ffmpeg -y -loglevel error -i "$SPLASH_SOURCE" -vf "scale=800:480:force_original_aspect_ratio=increase,crop=800:480" "$TMP_SPLASH" || cp "$SPLASH_SOURCE" "$TMP_SPLASH"
  else
    cp "$SPLASH_SOURCE" "$TMP_SPLASH"
  fi

  if ! run_root test -f "$THEME_SPLASH" || ! run_root cmp -s "$TMP_SPLASH" "$THEME_SPLASH"; then
    run_root install -m 0644 "$TMP_SPLASH" "$THEME_SPLASH"
    PLYMOUTH_CHANGED=1
  fi
  rm -f "$TMP_SPLASH"
else
  echo "    WARNING: $SPLASH_SOURCE not found; Plymouth splash image skipped."
fi

write_file_if_changed "${PLYMOUTH_THEME_DIR}/jukepi.plymouth" "0644" "root:root" <<EOF
[Plymouth Theme]
Name=JukePI
Description=JukePI Silent Boot Splash
ModuleName=script

[script]
ImageDir=${PLYMOUTH_THEME_DIR}
ScriptFile=${PLYMOUTH_THEME_DIR}/jukepi.script
EOF
if [[ "$FILE_WAS_UPDATED" -eq 1 ]]; then
  PLYMOUTH_CHANGED=1
fi

write_file_if_changed "${PLYMOUTH_THEME_DIR}/jukepi.script" "0644" "root:root" <<'EOF'
Window.SetBackgroundTopColor(0.0627, 0.0784, 0.1020);
Window.SetBackgroundBottomColor(0.0627, 0.0784, 0.1020);

splash_image = Image("splash.png");
screen_width = Window.GetWidth();
screen_height = Window.GetHeight();

if (screen_width > 0 && screen_height > 0) {
    resized_image = splash_image.Scale(screen_width, screen_height);
} else {
    resized_image = splash_image;
}

splash_sprite = Sprite(resized_image);
splash_sprite.SetX(Window.GetX() + Window.GetWidth() / 2 - resized_image.GetWidth() / 2);
splash_sprite.SetY(Window.GetY() + Window.GetHeight() / 2 - resized_image.GetHeight() / 2);
splash_sprite.SetZ(100);
EOF
if [[ "$FILE_WAS_UPDATED" -eq 1 ]]; then
  PLYMOUTH_CHANGED=1
fi

if command -v plymouth-set-default-theme >/dev/null 2>&1; then
  CURRENT_PLYMOUTH_THEME="$(plymouth-set-default-theme 2>/dev/null || true)"
  if [[ "$PLYMOUTH_CHANGED" -eq 1 || "$CURRENT_PLYMOUTH_THEME" != "jukepi" ]]; then
    echo "    Activating Plymouth theme 'jukepi' and updating initramfs..."
    run_root plymouth-set-default-theme -R jukepi
    NEEDS_REBOOT=1
  else
    echo "    Plymouth theme 'jukepi' is already active and up to date."
  fi
fi

# ---------------------------------------------------------------------------
# [6/7] Desktop Elimination & Splash Wallpaper Kiosk Session
# ---------------------------------------------------------------------------
echo "==> [6/7] Stripping desktop taskbar/icons and setting splash wallpaper..."
SPLASH_WALLPAPER="$SPLASH_SOURCE"

if [[ -f "$SPLASH_WALLPAPER" ]]; then
  for pcmanfm_conf in \
    "$JUKEPI_USER_HOME/.config/pcmanfm/LXDE-pi/desktop-items-0.conf" \
    "$JUKEPI_USER_HOME/.config/pcmanfm/LXDE-pi/desktop-items-HDMI-A-1.conf" \
    "$JUKEPI_USER_HOME/.config/pcmanfm/default/desktop-items-0.conf"; do
    write_file_if_changed "$pcmanfm_conf" "0644" "${JUKEPI_USER}:${JUKEPI_GROUP}" <<EOF
[*]
wallpaper_mode=stretch
wallpaper_common=1
wallpaper=${SPLASH_WALLPAPER}
desktop_bg=#10141a
desktop_fg=#ffffff
desktop_shadow=#10141a
desktop_font=Sans 12
show_wm_menu=0
show_documents=0
show_trash=0
show_mounts=0
folder=
EOF
  done
fi

ensure_wayfire_kiosk_config "$JUKEPI_USER_HOME/.config/wayfire.ini" "${JUKEPI_USER}:${JUKEPI_GROUP}"

write_file_if_changed "$JUKEPI_USER_HOME/.config/labwc/autostart" "0755" "${JUKEPI_USER}:${JUKEPI_GROUP}" <<'EOF'
# JukePI Kiosk Labwc Autostart (panel suppressed, splash wallpaper active)
pkill -f wf-panel-pi >/dev/null 2>&1 || true
if command -v pcmanfm >/dev/null 2>&1; then
  pcmanfm --desktop --profile LXDE-pi &
fi
EOF

write_file_if_changed "$JUKEPI_USER_HOME/.config/lxsession/LXDE-pi/autostart" "0644" "${JUKEPI_USER}:${JUKEPI_GROUP}" <<'EOF'
@pcmanfm --desktop --profile LXDE-pi
@xset s off
@xset -dpms
@xset s noblank
EOF

if [[ -d "$JUKEPI_USER_HOME/.config" ]]; then
  run_root chown -R "${JUKEPI_USER}:${JUKEPI_GROUP}" "$JUKEPI_USER_HOME/.config"
fi

run_root pkill -u "$JUKEPI_USER" -f wf-panel-pi >/dev/null 2>&1 || true
run_root pkill -u "$JUKEPI_USER" -f lxpanel >/dev/null 2>&1 || true

# Ensure graphical desktop autologin is active when raspi-config and lightdm are present
if command -v raspi-config >/dev/null 2>&1 && command -v systemctl >/dev/null 2>&1; then
  if systemctl list-unit-files lightdm.service >/dev/null 2>&1; then
    if [[ -f /etc/lightdm/lightdm.conf ]] && ! grep -qE "^[[:space:]]*autologin-user=${JUKEPI_USER}([[:space:]]|$)" /etc/lightdm/lightdm.conf; then
      echo "    Ensuring desktop autologin is enabled (raspi-config B4)..."
      run_root raspi-config nonint do_boot_behaviour B4 || true
      NEEDS_REBOOT=1
    fi
  fi
fi

# ---------------------------------------------------------------------------
# [7/7] Systemd Kiosk Unit jukepi.service
# ---------------------------------------------------------------------------
echo "==> [7/7] Configuring systemd kiosk service jukepi.service..."
write_file_if_changed /etc/systemd/system/jukepi.service "0644" "root:root" <<EOF
[Unit]
Description=JukePI Jukebox Kiosk Application
After=network.target sound.target pipewire.service systemd-user-sessions.service graphical.target lightdm.service
Wants=sound.target

[Service]
Type=simple
User=${JUKEPI_USER}
Group=${JUKEPI_GROUP}
WorkingDirectory=${APP_DIR}
Environment=JUKEPI_APP_DIR=${APP_DIR}
Environment=JUKEPI_DATA_DIR=${DATA_DIR}
Environment=JUKEPI_HOME=${JUKEPI_USER_HOME}
Environment=DISPLAY=:0
Environment=XDG_RUNTIME_DIR=/run/user/${JUKEPI_UID}
Environment=WAYLAND_DISPLAY=wayland-0
Environment=PATH=/opt/piper:${JUKEPI_USER_HOME}/.local/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
ExecStartPre=-/usr/bin/pkill -f wf-panel-pi
ExecStartPre=-/usr/bin/pkill -f lxpanel
ExecStart=${APP_DIR}/JukePI.Pi
Restart=always
RestartSec=2
StandardOutput=journal
StandardError=journal

[Install]
WantedBy=graphical.target
EOF
SERVICE_CHANGED="$FILE_WAS_UPDATED"

if [[ "$SERVICE_CHANGED" -eq 1 ]]; then
  run_root systemctl daemon-reload
fi
if ! systemctl is-enabled jukepi.service >/dev/null 2>&1; then
  run_root systemctl enable jukepi.service
fi

if [[ -x "$APP_DIR/JukePI.Pi" ]]; then
  if [[ "$NO_RESTART" -eq 0 ]]; then
    run_root systemctl restart jukepi.service
  elif ! systemctl is-active --quiet jukepi.service; then
    echo "    NOTE: jukepi.service is inactive (--no-restart set)."
  fi
  run_root systemctl --no-pager -n 10 status jukepi.service || true
else
  echo "    NOTE: ${APP_DIR}/JukePI.Pi not found yet; deploy application files and run: sudo systemctl start jukepi.service"
fi

write_reboot_marker "${JUKEPI_REBOOT_MARKER:-}" "$NEEDS_REBOOT"

echo "==> JukePI Raspberry Pi provisioning complete."
if [[ "$NEEDS_REBOOT" -eq 1 ]]; then
  echo "    REBOOT REQUIRED: Boot/kernel/Plymouth/group settings changed. Run: sudo reboot"
else
  echo "    All appliance settings were already up to date (no reboot required)."
fi
