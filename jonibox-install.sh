#!/usr/bin/env bash
# Idempotent Raspberry Pi OS (Debian 12 Bookworm) provisioning script for JoniBox.
set -euo pipefail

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

run_root() {
  if [[ "$(id -u)" -eq 0 ]]; then
    "$@"
  else
    sudo "$@"
  fi
}

run_as_jonibox() {
  if [[ "$(id -un)" == "$JONIBOX_USER" ]]; then
    "$@"
  else
    run_root sudo -u "$JONIBOX_USER" "$@"
  fi
}

ensure_boot_dtparam() {
  local config_file="$1"
  local param_name="$2"
  local param_value="$3"

  if grep -qE "^dtparam=${param_name}=${param_value}\b" "$config_file"; then
    return 0
  fi
  if grep -qE "^#?dtparam=${param_name}=" "$config_file"; then
    run_root sed -i -E "s|^#?dtparam=${param_name}=.*|dtparam=${param_name}=${param_value}|" "$config_file"
  else
    printf '\ndtparam=%s=%s\n' "$param_name" "$param_value" | run_root tee -a "$config_file" >/dev/null
  fi
}

echo "==> [1/7] Installing system packages via apt..."
APT_PACKAGES=(
  mpv
  python3
  python3-pip
  python3-pygame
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
)
run_root env DEBIAN_FRONTEND=noninteractive apt-get update
run_root env DEBIAN_FRONTEND=noninteractive apt-get install -y "${APT_PACKAGES[@]}"

echo "==> [2/7] Enabling SPI/audio hardware interfaces and user groups..."
if command -v raspi-config >/dev/null 2>&1; then
  run_root raspi-config nonint do_spi 0 || true
fi

BOOT_CONFIG=""
for candidate in /boot/firmware/config.txt /boot/config.txt; do
  if [[ -f "$candidate" ]]; then
    BOOT_CONFIG="$candidate"
    break
  fi
done
if [[ -n "$BOOT_CONFIG" ]]; then
  ensure_boot_dtparam "$BOOT_CONFIG" "spi" "on"
  ensure_boot_dtparam "$BOOT_CONFIG" "audio" "on"
fi

TARGET_GROUPS=(spi gpio audio input video render netdev)
VALID_GROUPS=()
for grp in "${TARGET_GROUPS[@]}"; do
  if getent group "$grp" >/dev/null 2>&1; then
    VALID_GROUPS+=("$grp")
  fi
done
if ((${#VALID_GROUPS[@]} > 0)); then
  JOINED_GROUPS="$(IFS=,; echo "${VALID_GROUPS[*]}")"
  run_root usermod -aG "$JOINED_GROUPS" "$JONIBOX_USER"
fi

echo "==> [3/7] Installing Python dependencies for '$JONIBOX_USER'..."
PIP_PACKAGES=(
  mfrc522
  fastapi
  uvicorn
  python-multipart
)
run_as_jonibox pip3 install --upgrade --break-system-packages "${PIP_PACKAGES[@]}"

echo "==> [4/7] Preparing directories, runtime files, and config.json..."
run_root mkdir -p "$JONIBOX_DIR/music" "$JONIBOX_DIR/assets"
run_root chmod 0777 "$JONIBOX_DIR/music"

if [[ "$SCRIPT_DIR" != "$JONIBOX_DIR" && -d "$SCRIPT_DIR/jonibox" ]]; then
  run_root rm -rf "$JONIBOX_DIR/jonibox"
  run_root cp -r "$SCRIPT_DIR/jonibox" "$JONIBOX_DIR/jonibox"

  if [[ -d "$SCRIPT_DIR/assets" ]]; then
    run_root cp -r "$SCRIPT_DIR/assets/." "$JONIBOX_DIR/assets/"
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
  }
}
EOF
  fi
fi

for path in "$JONIBOX_DIR/jonibox" "$JONIBOX_DIR/music" "$JONIBOX_DIR/assets" "$JONIBOX_DIR/config.json"; do
  if [[ -e "$path" ]]; then
    run_root chown -R "$JONIBOX_USER:$JONIBOX_GROUP" "$path"
  fi
done
if [[ -f "$JONIBOX_DIR/jonibox/main.py" ]]; then
  run_root chmod +x "$JONIBOX_DIR/jonibox/main.py"
fi

echo "==> [5/7] Configuring Samba share [Musik] and Avahi mDNS..."
if [[ -f /etc/samba/smb.conf ]]; then
  if ! grep -qE '^\[Musik\]' /etc/samba/smb.conf; then
    run_root cp /etc/samba/smb.conf "/etc/samba/smb.conf.bak.$(date +%Y%m%d%H%M%S)"
    run_root tee -a /etc/samba/smb.conf >/dev/null <<EOF

[Musik]
   path = ${JONIBOX_DIR}/music
   browseable = yes
   writeable = yes
   guest ok = yes
   public = yes
   create mask = 0777
   directory mask = 0777
   force user = ${JONIBOX_USER}
EOF
  fi
fi
run_root systemctl enable smbd avahi-daemon
run_root systemctl restart smbd avahi-daemon

echo "==> [6/7] Installing systemd unit jonibox.service..."
run_root tee /etc/systemd/system/jonibox.service >/dev/null <<EOF
[Unit]
Description=JoniBox Jukebox Kiosk Application
After=network.target sound.target pipewire.service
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
ExecStart=/usr/bin/python3 ${JONIBOX_DIR}/jonibox/main.py
Restart=always
RestartSec=2
StandardOutput=journal
StandardError=journal

[Install]
WantedBy=graphical.target
EOF

echo "==> [7/7] Enabling and starting jonibox.service..."
run_root systemctl daemon-reload
run_root systemctl enable jonibox.service

if [[ -f "$JONIBOX_DIR/jonibox/main.py" ]]; then
  run_root systemctl restart jonibox.service
  run_root systemctl --no-pager -n 10 status jonibox.service || true
else
  echo "NOTE: ${JONIBOX_DIR}/jonibox/main.py not found yet; deploy application files and run: sudo systemctl start jonibox.service"
fi

echo "==> JoniBox Raspberry Pi setup complete."
echo "    Note: If SPI or user groups were newly enabled, reboot once: sudo reboot"
