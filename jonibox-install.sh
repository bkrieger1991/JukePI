#!/usr/bin/env bash
# Idempotent Raspberry Pi OS (Debian 12 Bookworm) provisioning & kiosk setup script for JoniBox.
set -euo pipefail

NEEDS_REBOOT=0
FILE_WAS_UPDATED=0
SERVICE_CHANGED=0
PLYMOUTH_CHANGED=0

run_root() {
  if [[ "$(id -u)" -eq 0 ]] || [[ "${JONIBOX_NO_SUDO:-0}" == "1" ]]; then
    "$@"
  else
    sudo "$@"
  fi
}

run_as_jonibox() {
  local target_user="${JONIBOX_USER:-jonibox}"
  if [[ "$(id -un)" == "$target_user" ]] || [[ "${JONIBOX_NO_SUDO:-0}" == "1" ]]; then
    "$@"
  else
    run_root sudo -u "$target_user" "$@"
  fi
}

backup_once_if_missing() {
  local target_file="$1"
  local backup_file="${target_file}.bak.jonibox"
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
  if [[ -n "$owner_group" ]] && [[ "${JONIBOX_NO_SUDO:-0}" != "1" ]]; then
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

ensure_samba_musik_config() {
  local smb_conf="$1"
  local music_dir="$2"
  local smb_user="${3:-jonibox}"
  local smb_group="${4:-$smb_user}"
  local tmp_rendered
  tmp_rendered="$(mktemp)"

  if run_root test -f "$smb_conf"; then
    backup_once_if_missing "$smb_conf"
    run_root awk -v music_dir="$music_dir" -v smb_user="$smb_user" -v smb_group="$smb_group" '
      function print_musik_section() {
        print "[Musik]"
        print "   comment = JoniBox Musikbibliothek"
        print "   path = " music_dir
        print "   browseable = yes"
        print "   writeable = yes"
        print "   read only = no"
        print "   guest ok = yes"
        print "   public = yes"
        print "   force user = " smb_user
        print "   force group = " smb_group
        print "   create mask = 0666"
        print "   directory mask = 0777"
        print "   force create mode = 0666"
        print "   force directory mode = 0777"
      }
      function finish_global() {
        if (in_global == 1) {
          if (seen_map_guest == 0) print "   map to guest = Bad User"
          if (seen_guest_acct == 0) print "   guest account = nobody"
          if (seen_min_proto == 0) print "   server min protocol = SMB2"
          in_global = 0
        }
      }
      BEGIN {
        in_global = 0
        saw_global = 0
        seen_map_guest = 0
        seen_guest_acct = 0
        seen_min_proto = 0
        in_musik = 0
        saw_musik = 0
      }
      /^[[:space:]]*\[global\][[:space:]]*$/ {
        finish_global()
        in_musik = 0
        in_global = 1
        saw_global = 1
        print "[global]"
        next
      }
      /^[[:space:]]*\[Musik\][[:space:]]*$/ {
        finish_global()
        in_musik = 1
        saw_musik = 1
        print_musik_section()
        next
      }
      /^[[:space:]]*\[.*\][[:space:]]*$/ {
        finish_global()
        in_musik = 0
        print $0
        next
      }
      {
        if (in_musik == 1) {
          next
        }
        if (in_global == 1) {
          if ($0 ~ /^[[:space:]]*map[[:space:]]+to[[:space:]]+guest[[:space:]]*=/) {
            print "   map to guest = Bad User"
            seen_map_guest = 1
            next
          }
          if ($0 ~ /^[[:space:]]*guest[[:space:]]+account[[:space:]]*=/) {
            print "   guest account = nobody"
            seen_guest_acct = 1
            next
          }
          if ($0 ~ /^[[:space:]]*(server[[:space:]]+)?min[[:space:]]+protocol[[:space:]]*=/) {
            print "   server min protocol = SMB2"
            seen_min_proto = 1
            next
          }
        }
        print $0
      }
      END {
        finish_global()
        if (saw_global == 0) {
          if (NR > 0) print ""
          print "[global]"
          print "   map to guest = Bad User"
          print "   guest account = nobody"
          print "   server min protocol = SMB2"
        }
        if (saw_musik == 0) {
          print ""
          print_musik_section()
        }
      }
    ' "$smb_conf" > "$tmp_rendered"
  else
    cat > "$tmp_rendered" <<EOF
[global]
   workgroup = WORKGROUP
   map to guest = Bad User
   guest account = nobody
   server min protocol = SMB2

[Musik]
   comment = JoniBox Musikbibliothek
   path = ${music_dir}
   browseable = yes
   writeable = yes
   read only = no
   guest ok = yes
   public = yes
   force user = ${smb_user}
   force group = ${smb_group}
   create mask = 0666
   directory mask = 0777
   force create mode = 0666
   force directory mode = 0777
EOF
  fi

  write_file_if_changed "$smb_conf" "0644" "" < "$tmp_rendered"
  rm -f "$tmp_rendered"
}

if [[ "${JONIBOX_SOURCE_HELPERS_ONLY:-0}" == "1" ]]; then
  return 0 2>/dev/null || exit 0
fi

KIOSK_ONLY=0
FORCE_PACKAGES=0
NO_RESTART=0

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
    -h|--help)
      cat <<'USAGE'
Usage: ./jonibox-install.sh [OPTIONS]

Idempotent Raspberry Pi OS (Debian 12 Bookworm) provisioning script for JoniBox.

Options:
  --kiosk-only, --skip-packages  Skip apt and pip3 package checks/installs
  --force-packages               Force apt-get update/install and pip3 --upgrade
  --no-restart                   Do not restart jonibox.service at the end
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

RAW_USER="${JONIBOX_USER:-${SUDO_USER:-jonibox}}"
if [[ "$RAW_USER" == "root" ]]; then
  RAW_USER="jonibox"
fi
JONIBOX_USER="$RAW_USER"

if ! id "$JONIBOX_USER" >/dev/null 2>&1; then
  echo "ERROR: Target user '$JONIBOX_USER' does not exist. Create the user or set JONIBOX_USER." >&2
  exit 1
fi

JONIBOX_UID="$(id -u "$JONIBOX_USER")"
JONIBOX_GROUP="$(id -gn "$JONIBOX_USER")"
JONIBOX_DIR="${JONIBOX_DIR:-/home/$JONIBOX_USER}"
SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

# ---------------------------------------------------------------------------
# [1/9] System packages via apt
# ---------------------------------------------------------------------------
if [[ "$KIOSK_ONLY" -eq 1 ]]; then
  echo "==> [1/9] Skipping system package installation (--kiosk-only)."
else
  echo "==> [1/9] Checking required system packages via apt..."
  APT_PACKAGES=(
    mpv
    python3
    python3-pip
    python3-pil
    python3-pygame
    fonts-noto-color-emoji
    python3-spidev
    python3-rpi.gpio
    python3-lgpio
    pipewire
    pipewire-pulse
    wireplumber
    wlopm
    wlr-randr
    x11-xserver-utils
    samba
    avahi-daemon
    wireless-tools
    plymouth
    plymouth-themes
  )
  OPTIONAL_APT_PACKAGES=(
    pixbuf-loader
    plymouth-label
    unclutter
    espeak-ng
    libttspico-utils
    wsdd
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
# [2/9] Hardware interfaces (SPI/Audio) & user groups
# ---------------------------------------------------------------------------
echo "==> [2/9] Checking SPI/audio hardware interfaces and user groups..."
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

TARGET_GROUPS=(spi gpio audio input video render netdev tty)
CURRENT_GROUPS=" $(id -nG "$JONIBOX_USER") "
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
  echo "    Adding '$JONIBOX_USER' to groups: $JOINED_GROUPS"
  run_root usermod -aG "$JOINED_GROUPS" "$JONIBOX_USER"
  NEEDS_REBOOT=1
else
  echo "    User '$JONIBOX_USER' already belongs to all required groups."
fi

# ---------------------------------------------------------------------------
# [3/9] Python dependencies via pip3
# ---------------------------------------------------------------------------
if [[ "$KIOSK_ONLY" -eq 1 ]]; then
  echo "==> [3/9] Skipping Python pip3 checks (--kiosk-only)."
else
  echo "==> [3/9] Checking Python dependencies for '$JONIBOX_USER'..."
  PIP_PACKAGES=(
    mfrc522
    fastapi
    uvicorn
    python-multipart
  )
  if [[ "$FORCE_PACKAGES" -eq 1 ]] || ! run_as_jonibox python3 -c "import mfrc522, fastapi, uvicorn, multipart" >/dev/null 2>&1; then
    echo "    Installing/updating Python packages via pip3..."
    run_as_jonibox pip3 install --upgrade --break-system-packages "${PIP_PACKAGES[@]}"
  else
    echo "    All required Python pip3 packages are already available."
  fi
fi

# ---------------------------------------------------------------------------
# [4/9] Directories, runtime files, config.json & sudoers
# ---------------------------------------------------------------------------
echo "==> [4/9] Preparing directories, runtime files, config.json, and sudoers..."
run_root mkdir -p "$JONIBOX_DIR/music" "$JONIBOX_DIR/assets" "$JONIBOX_DIR/assets/piper" "$JONIBOX_DIR/Alarms" "$JONIBOX_DIR/scripts"
run_root chmod 0755 "$JONIBOX_DIR"
run_root chmod 0777 "$JONIBOX_DIR/music"

if [[ "$SCRIPT_DIR" != "$JONIBOX_DIR" && -d "$SCRIPT_DIR/jonibox" ]]; then
  run_root rm -rf "$JONIBOX_DIR/jonibox"
  run_root cp -r "$SCRIPT_DIR/jonibox" "$JONIBOX_DIR/jonibox"

  if [[ -d "$SCRIPT_DIR/assets" ]]; then
    run_root cp -r "$SCRIPT_DIR/assets/." "$JONIBOX_DIR/assets/"
  fi

  if [[ -d "$SCRIPT_DIR/Alarms" ]]; then
    run_root cp -r "$SCRIPT_DIR/Alarms/." "$JONIBOX_DIR/Alarms/"
  fi

  if [[ -d "$SCRIPT_DIR/scripts" ]]; then
    run_root cp -r "$SCRIPT_DIR/scripts/." "$JONIBOX_DIR/scripts/"
  fi

  shopt -s nullglob
  for mascot_file in "$SCRIPT_DIR"/music/*.jpg; do
    run_root cp "$mascot_file" "$JONIBOX_DIR/music/"
  done
  shopt -u nullglob

  if [[ -f "$SCRIPT_DIR/INSTALL.md" ]]; then
    run_root cp "$SCRIPT_DIR/INSTALL.md" "$JONIBOX_DIR/INSTALL.md"
  fi
fi

if [[ ! -f "$JONIBOX_DIR/config.json" ]]; then
  if [[ -f "$SCRIPT_DIR/config.json" ]]; then
    run_root cp "$SCRIPT_DIR/config.json" "$JONIBOX_DIR/config.json"
  else
    run_root tee "$JONIBOX_DIR/config.json" >/dev/null <<'EOF'
{
  "version": 1,
  "device_name": "JoniBox",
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
    "day_mascot_end": "17:00"
  },
  "usage_limits": {
    "enabled": false,
    "morning_start": "07:00",
    "evening_end": "20:00",
    "weekend_morning_start": "08:00",
    "weekend_evening_end": "21:00"
  },
  "network": {
    "api_port": 8080,
    "api_token": ""
  },
  "announcement": {
    "enabled": true,
    "min_volume": 60,
    "chime_enabled": true,
    "display_hold_seconds": 6,
    "tts_engine": "auto",
    "piper_model": "/home/jonibox/assets/piper/de_DE-thorsten-medium.onnx",
    "piper_length_scale": 1.0
  }
}
EOF
  fi
fi

for path in "$JONIBOX_DIR/jonibox" "$JONIBOX_DIR/music" "$JONIBOX_DIR/assets" "$JONIBOX_DIR/Alarms" "$JONIBOX_DIR/scripts" "$JONIBOX_DIR/config.json"; do
  if [[ -e "$path" ]]; then
    run_root chown -R "$JONIBOX_USER:$JONIBOX_GROUP" "$path"
  fi
done
if [[ -f "$JONIBOX_DIR/jonibox/main.py" ]]; then
  run_root chmod +x "$JONIBOX_DIR/jonibox/main.py"
fi
if [[ -f "$JONIBOX_DIR/scripts/setup_https.sh" ]]; then
  run_root chmod +x "$JONIBOX_DIR/scripts/setup_https.sh"
fi
if [[ -f "$JONIBOX_DIR/scripts/setup_piper.sh" ]]; then
  run_root chmod +x "$JONIBOX_DIR/scripts/setup_piper.sh"
fi
if [[ -f "$JONIBOX_DIR/scripts/setup_smb.sh" ]]; then
  run_root chmod +x "$JONIBOX_DIR/scripts/setup_smb.sh"
fi

SUDOERS_TMP="$(mktemp)"
cat > "$SUDOERS_TMP" <<EOF
${JONIBOX_USER} ALL=(ALL) NOPASSWD: /usr/bin/systemctl reboot, /usr/bin/systemctl poweroff, /usr/bin/systemctl restart jonibox.service
EOF
if ! run_root test -f /etc/sudoers.d/jonibox || ! run_root cmp -s "$SUDOERS_TMP" /etc/sudoers.d/jonibox; then
  if command -v visudo >/dev/null 2>&1; then
    run_root visudo -cf "$SUDOERS_TMP"
  fi
  run_root install -m 0440 "$SUDOERS_TMP" /etc/sudoers.d/jonibox
  run_root chown root:root /etc/sudoers.d/jonibox
  echo "    Installed /etc/sudoers.d/jonibox."
else
  echo "    /etc/sudoers.d/jonibox is already up to date."
fi
rm -f "$SUDOERS_TMP"

# ---------------------------------------------------------------------------
# [5/9] Silent Boot Configuration (config.txt & cmdline.txt)
# ---------------------------------------------------------------------------
echo "==> [5/9] Configuring silent boot in config.txt and cmdline.txt..."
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
# [6/9] Custom Plymouth Boot Splash Theme (jonibox)
# ---------------------------------------------------------------------------
echo "==> [6/9] Configuring custom Plymouth boot splash theme (jonibox)..."
PLYMOUTH_THEME_DIR="/usr/share/plymouth/themes/jonibox"
run_root mkdir -p "$PLYMOUTH_THEME_DIR"

SPLASH_SOURCE="$JONIBOX_DIR/assets/jonibox_splash.png"
SPLASH_800X480="$JONIBOX_DIR/assets/jonibox_splash_800x480.png"
THEME_SPLASH="$PLYMOUTH_THEME_DIR/splash.png"

if [[ -f "$SPLASH_SOURCE" ]]; then
  TMP_SPLASH="$(mktemp --suffix=.png 2>/dev/null || mktemp)"
  python3 - "$SPLASH_SOURCE" "$TMP_SPLASH" <<'PYEOF'
import shutil
import sys

src_path, dst_path = sys.argv[1], sys.argv[2]
try:
    from PIL import Image

    with Image.open(src_path) as img:
        if img.size != (800, 480):
            img = img.convert("RGBA").resize((800, 480), Image.Resampling.LANCZOS)
        img.save(dst_path, format="PNG")
except Exception:
    try:
        import os
        os.environ["SDL_VIDEODRIVER"] = "dummy"
        os.environ["SDL_AUDIODRIVER"] = "dummy"
        import pygame

        pygame.init()
        surf = pygame.image.load(src_path)
        if surf.get_size() != (800, 480):
            surf = pygame.transform.smoothscale(surf, (800, 480))
        pygame.image.save(surf, dst_path)
        pygame.quit()
    except Exception:
        shutil.copyfile(src_path, dst_path)
PYEOF

  if ! run_root test -f "$SPLASH_800X480" || ! run_root cmp -s "$TMP_SPLASH" "$SPLASH_800X480"; then
    run_root install -m 0644 "$TMP_SPLASH" "$SPLASH_800X480"
    run_root chown "$JONIBOX_USER:$JONIBOX_GROUP" "$SPLASH_800X480"
  fi

  if ! run_root test -f "$THEME_SPLASH" || ! run_root cmp -s "$TMP_SPLASH" "$THEME_SPLASH"; then
    run_root install -m 0644 "$TMP_SPLASH" "$THEME_SPLASH"
    PLYMOUTH_CHANGED=1
  fi
  rm -f "$TMP_SPLASH"
else
  echo "    WARNING: $SPLASH_SOURCE not found; Plymouth splash image skipped."
fi

write_file_if_changed "${PLYMOUTH_THEME_DIR}/jonibox.plymouth" "0644" "root:root" <<EOF
[Plymouth Theme]
Name=JoniBox
Description=JoniBox Silent Boot Splash
ModuleName=script

[script]
ImageDir=${PLYMOUTH_THEME_DIR}
ScriptFile=${PLYMOUTH_THEME_DIR}/jonibox.script
EOF
if [[ "$FILE_WAS_UPDATED" -eq 1 ]]; then
  PLYMOUTH_CHANGED=1
fi

write_file_if_changed "${PLYMOUTH_THEME_DIR}/jonibox.script" "0644" "root:root" <<'EOF'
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
  if [[ "$PLYMOUTH_CHANGED" -eq 1 || "$CURRENT_PLYMOUTH_THEME" != "jonibox" ]]; then
    echo "    Activating Plymouth theme 'jonibox' and updating initramfs..."
    run_root plymouth-set-default-theme -R jonibox
    NEEDS_REBOOT=1
  else
    echo "    Plymouth theme 'jonibox' is already active and up to date."
  fi
fi

# ---------------------------------------------------------------------------
# [7/9] Desktop Elimination & Splash Wallpaper Kiosk Session
# ---------------------------------------------------------------------------
echo "==> [7/9] Stripping desktop taskbar/icons and setting splash wallpaper..."
SPLASH_WALLPAPER="$SPLASH_SOURCE"
if [[ -f "$SPLASH_800X480" ]]; then
  SPLASH_WALLPAPER="$SPLASH_800X480"
fi

if [[ -f "$SPLASH_WALLPAPER" ]]; then
  for pcmanfm_conf in \
    "$JONIBOX_DIR/.config/pcmanfm/LXDE-pi/desktop-items-0.conf" \
    "$JONIBOX_DIR/.config/pcmanfm/LXDE-pi/desktop-items-HDMI-A-1.conf" \
    "$JONIBOX_DIR/.config/pcmanfm/default/desktop-items-0.conf"; do
    write_file_if_changed "$pcmanfm_conf" "0644" "${JONIBOX_USER}:${JONIBOX_GROUP}" <<EOF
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

ensure_wayfire_kiosk_config "$JONIBOX_DIR/.config/wayfire.ini" "${JONIBOX_USER}:${JONIBOX_GROUP}"

write_file_if_changed "$JONIBOX_DIR/.config/labwc/autostart" "0755" "${JONIBOX_USER}:${JONIBOX_GROUP}" <<'EOF'
# JoniBox Kiosk Labwc Autostart (panel suppressed, splash wallpaper active)
pkill -f wf-panel-pi >/dev/null 2>&1 || true
if command -v pcmanfm >/dev/null 2>&1; then
  pcmanfm --desktop --profile LXDE-pi &
fi
EOF

write_file_if_changed "$JONIBOX_DIR/.config/lxsession/LXDE-pi/autostart" "0644" "${JONIBOX_USER}:${JONIBOX_GROUP}" <<'EOF'
@pcmanfm --desktop --profile LXDE-pi
@xset s off
@xset -dpms
@xset s noblank
EOF

if [[ -d "$JONIBOX_DIR/.config" ]]; then
  run_root chown -R "${JONIBOX_USER}:${JONIBOX_GROUP}" "$JONIBOX_DIR/.config"
fi

run_root pkill -u "$JONIBOX_USER" -f wf-panel-pi >/dev/null 2>&1 || true
run_root pkill -u "$JONIBOX_USER" -f lxpanel >/dev/null 2>&1 || true

# ---------------------------------------------------------------------------
# [8/9] Samba Share [Musik] & Avahi mDNS
# ---------------------------------------------------------------------------
echo "==> [8/9] Configuring Samba share [Musik] and Avahi mDNS..."
SMB_CHANGED=0
run_root chmod 0755 "$JONIBOX_DIR"
run_root chmod 0777 "$JONIBOX_DIR/music"

ensure_samba_musik_config /etc/samba/smb.conf "${JONIBOX_DIR}/music" "${JONIBOX_USER}" "${JONIBOX_GROUP}"
SMB_CHANGED="$FILE_WAS_UPDATED"

SMB_PASSWORD="${JONIBOX_SMB_PASSWORD:-jonibox}"
if command -v smbpasswd >/dev/null 2>&1; then
  HAS_SMB_USER=0
  if command -v pdbedit >/dev/null 2>&1 && run_root pdbedit -L 2>/dev/null | grep -qE "^${JONIBOX_USER}:"; then
    HAS_SMB_USER=1
  fi
  if [[ "$HAS_SMB_USER" -eq 0 ]] || [[ "${JONIBOX_RESET_SMB_PASSWORD:-0}" == "1" ]]; then
    echo "    Configuring Samba user '${JONIBOX_USER}' for Windows 10/11 SMB access..."
    printf '%s\n%s\n' "$SMB_PASSWORD" "$SMB_PASSWORD" | run_root smbpasswd -s -a "$JONIBOX_USER" >/dev/null
    run_root smbpasswd -e "$JONIBOX_USER" >/dev/null
    SMB_CHANGED=1
  fi
fi

if ! systemctl is-enabled smbd >/dev/null 2>&1 || ! systemctl is-enabled avahi-daemon >/dev/null 2>&1; then
  run_root systemctl enable smbd avahi-daemon
fi
if systemctl list-unit-files nmbd.service >/dev/null 2>&1; then
  systemctl is-enabled nmbd >/dev/null 2>&1 || run_root systemctl enable nmbd || true
fi
if systemctl list-unit-files wsdd.service >/dev/null 2>&1; then
  systemctl is-enabled wsdd >/dev/null 2>&1 || run_root systemctl enable wsdd || true
  systemctl is-active --quiet wsdd || run_root systemctl restart wsdd || true
fi
if [[ "$SMB_CHANGED" -eq 1 ]] || ! systemctl is-active --quiet smbd; then
  run_root systemctl restart smbd
  if systemctl list-unit-files nmbd.service >/dev/null 2>&1; then
    run_root systemctl restart nmbd || true
  fi
fi
if ! systemctl is-active --quiet avahi-daemon; then
  run_root systemctl restart avahi-daemon
fi

# ---------------------------------------------------------------------------
# [9/9] Systemd Kiosk Unit jonibox.service
# ---------------------------------------------------------------------------
echo "==> [9/9] Configuring systemd kiosk service jonibox.service..."
write_file_if_changed /etc/systemd/system/jonibox.service "0644" "root:root" <<EOF
[Unit]
Description=JoniBox Jukebox Kiosk Application
After=network.target sound.target pipewire.service systemd-user-sessions.service graphical.target lightdm.service
Wants=sound.target

[Service]
Type=simple
User=${JONIBOX_USER}
Group=${JONIBOX_GROUP}
WorkingDirectory=${JONIBOX_DIR}
Environment=DISPLAY=:0
Environment=XDG_RUNTIME_DIR=/run/user/${JONIBOX_UID}
Environment=WAYLAND_DISPLAY=wayland-0
Environment=SDL_AUDIODRIVER=dummy
Environment=PATH=/opt/piper:/home/${JONIBOX_USER}/.local/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
ExecStartPre=-/usr/bin/pkill -f wf-panel-pi
ExecStartPre=-/usr/bin/pkill -f lxpanel
ExecStart=/usr/bin/python3 ${JONIBOX_DIR}/jonibox/main.py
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
if ! systemctl is-enabled jonibox.service >/dev/null 2>&1; then
  run_root systemctl enable jonibox.service
fi

if [[ -f "$JONIBOX_DIR/jonibox/main.py" ]]; then
  if [[ "$NO_RESTART" -eq 0 ]]; then
    run_root systemctl restart jonibox.service
  elif ! systemctl is-active --quiet jonibox.service; then
    echo "    NOTE: jonibox.service is inactive (--no-restart set)."
  fi
  run_root systemctl --no-pager -n 10 status jonibox.service || true
else
  echo "    NOTE: ${JONIBOX_DIR}/jonibox/main.py not found yet; deploy application files and run: sudo systemctl start jonibox.service"
fi

echo "==> JoniBox Raspberry Pi provisioning complete."
if [[ "$NEEDS_REBOOT" -eq 1 ]]; then
  echo "    REBOOT REQUIRED: Boot/kernel/Plymouth/group settings changed. Run: sudo reboot"
else
  echo "    All appliance settings were already up to date (no reboot required)."
fi
