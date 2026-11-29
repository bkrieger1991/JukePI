#!/usr/bin/env bash
# Idempotent uninstaller for JukePI on Raspberry Pi OS (reverts jukepi-install.sh, bootstrap-pi.sh, and setup_piper.sh).
set -euo pipefail

APP_DIR="${JUKEPI_APP_DIR:-/opt/jukepi}"
DATA_DIR="${JUKEPI_DATA_DIR:-/var/lib/jukepi}"
CLI_USER=""
KEEP_DATA=0
KEEP_PIPER=0
AUTO_REBOOT=0

print_usage() {
  cat <<'USAGE'
Usage: sudo /opt/jukepi/uninstall.sh [OPTIONS]

Completely removes JukePI from the Raspberry Pi and restores normal boot
output, default Plymouth splash, desktop panel/taskbar, and getty@tty1.

Options:
  --user <name>       Target desktop user (auto-detected)
  --app-dir <path>    Installed app directory (default: /opt/jukepi)
  --data-dir <path>   Data directory (default: /var/lib/jukepi)
  --keep-data         Keep music/ and alarms/ inside the data directory
  --keep-piper        Keep offline Piper binary in /opt/piper
  --reboot            Automatically reboot when finished
  -h, --help          Show this help message and exit
USAGE
}

while (($# > 0)); do
  case "$1" in
    --user)
      (($# < 2)) && { echo "ERROR: Missing value for --user." >&2; exit 1; }
      CLI_USER="$2"
      shift
      ;;
    --app-dir)
      (($# < 2)) && { echo "ERROR: Missing value for --app-dir." >&2; exit 1; }
      APP_DIR="${2%/}"
      shift
      ;;
    --data-dir)
      (($# < 2)) && { echo "ERROR: Missing value for --data-dir." >&2; exit 1; }
      DATA_DIR="${2%/}"
      shift
      ;;
    --keep-data)
      KEEP_DATA=1
      ;;
    --keep-piper)
      KEEP_PIPER=1
      ;;
    --reboot)
      AUTO_REBOOT=1
      ;;
    -h|--help)
      print_usage
      exit 0
      ;;
    *)
      echo "ERROR: Unknown option '$1'. Run with --help for usage." >&2
      exit 1
      ;;
  esac
  shift
done

run_root() {
  if [[ "$(id -u)" -eq 0 ]] || [[ "${JUKEPI_NO_SUDO:-0}" == "1" ]]; then
    "$@"
  else
    sudo "$@"
  fi
}

resolve_target_user() {
  local candidate="${CLI_USER:-${JUKEPI_USER:-}}"
  if [[ -z "$candidate" ]]; then
    candidate="${SUDO_USER:-}"
  fi
  if [[ -z "$candidate" || "$candidate" == "root" ]]; then
    if [[ -f /etc/systemd/system/jukepi.service ]]; then
      candidate="$(sed -nE 's/^[[:space:]]*User=([^[:space:]]+).*$/\1/p' /etc/systemd/system/jukepi.service | head -n 1 || true)"
    fi
  fi
  if [[ -z "$candidate" || "$candidate" == "root" ]]; then
    if id jukepi >/dev/null 2>&1; then
      candidate="jukepi"
    else
      candidate="$(getent passwd 1000 2>/dev/null | cut -d: -f1 || true)"
    fi
  fi
  printf '%s' "$candidate"
}

TARGET_USER="$(resolve_target_user)"
USER_HOME=""
if [[ -n "$TARGET_USER" ]] && id "$TARGET_USER" >/dev/null 2>&1; then
  USER_HOME="$(getent passwd "$TARGET_USER" 2>/dev/null | cut -d: -f6 || true)"
  [[ -z "$USER_HOME" || "$USER_HOME" == "/" ]] && USER_HOME="/home/${TARGET_USER}"
fi

echo "==> Uninstalling JukePI (app=${APP_DIR}, data=${DATA_DIR}, user=${TARGET_USER:-unknown})..."

# ---------------------------------------------------------------------------
# [1/6] Stop & remove systemd service, standalone processes & sudoers
# ---------------------------------------------------------------------------
echo "==> [1/6] Stopping jukepi.service and removing systemd/sudoers configuration..."
if command -v systemctl >/dev/null 2>&1; then
  run_root systemctl stop jukepi.service 2>/dev/null || true
  run_root systemctl disable jukepi.service 2>/dev/null || true
fi
run_root rm -f /etc/systemd/system/jukepi.service /etc/sudoers.d/jukepi
if command -v systemctl >/dev/null 2>&1; then
  run_root systemctl daemon-reload 2>/dev/null || true
  run_root systemctl reset-failed 2>/dev/null || true
fi
run_root pkill -TERM -f "${APP_DIR}/JukePI.Pi" >/dev/null 2>&1 || true

# ---------------------------------------------------------------------------
# [2/6] Restore boot configuration (config.txt, cmdline.txt & getty@tty1)
# ---------------------------------------------------------------------------
echo "==> [2/6] Restoring boot console, kernel cmdline, and config.txt..."
for boot_file in /boot/firmware/config.txt /boot/config.txt /boot/firmware/cmdline.txt /boot/cmdline.txt; do
  if [[ -f "${boot_file}.bak.jukepi" ]]; then
    run_root mv -f "${boot_file}.bak.jukepi" "$boot_file"
    echo "    Restored $boot_file from ${boot_file}.bak.jukepi."
  fi
done

# Ensure silent-boot keys/flags are removed cleanly even if no backup existed
for cfg_file in /boot/firmware/config.txt /boot/config.txt; do
  if [[ -f "$cfg_file" ]]; then
    run_root sed -i -E '/^[[:space:]]*(disable_splash|avoid_warnings)=/d' "$cfg_file"
  fi
done

for cmdline_file in /boot/firmware/cmdline.txt /boot/cmdline.txt; do
  if [[ -f "$cmdline_file" ]]; then
    run_root sed -i -E \
      's/\bconsole=tty3\b/console=tty1/g; s/\b(quiet|splash|loglevel=3|logo\.nologo|vt\.global_cursor_default=0|plymouth\.ignore-serial-consoles)\b//g; s/[[:space:]]+/ /g; s/^[[:space:]]+//; s/[[:space:]]+$//' \
      "$cmdline_file"
  fi
done

if command -v systemctl >/dev/null 2>&1 && systemctl list-unit-files 'getty@.service' >/dev/null 2>&1; then
  run_root systemctl enable getty@tty1.service 2>/dev/null || true
fi

# ---------------------------------------------------------------------------
# [3/6] Reset Plymouth boot splash theme to Raspberry Pi default
# ---------------------------------------------------------------------------
echo "==> [3/6] Resetting Plymouth splash theme and removing custom theme..."
if command -v plymouth-set-default-theme >/dev/null 2>&1; then
  DEFAULT_THEME=""
  for theme_candidate in pix spinner bgrt text; do
    if [[ -d "/usr/share/plymouth/themes/${theme_candidate}" ]]; then
      DEFAULT_THEME="$theme_candidate"
      break
    fi
  done
  if [[ -n "$DEFAULT_THEME" ]]; then
    run_root plymouth-set-default-theme -R "$DEFAULT_THEME" || true
  fi
fi
run_root rm -rf /usr/share/plymouth/themes/jukepi

# ---------------------------------------------------------------------------
# [4/6] Restore desktop taskbar, panel, and wallpaper defaults
# ---------------------------------------------------------------------------
echo "==> [4/6] Removing kiosk desktop overrides for user '${TARGET_USER:-unknown}'..."
if [[ -n "$USER_HOME" && -d "$USER_HOME/.config" ]]; then
  run_root rm -f \
    "$USER_HOME/.config/pcmanfm/LXDE-pi/desktop-items-0.conf" \
    "$USER_HOME/.config/pcmanfm/LXDE-pi/desktop-items-HDMI-A-1.conf" \
    "$USER_HOME/.config/pcmanfm/default/desktop-items-0.conf" \
    "$USER_HOME/.config/labwc/autostart" \
    "$USER_HOME/.config/lxsession/LXDE-pi/autostart" \
    "$USER_HOME/.config/wayfire.ini"

  # Remove empty override directories left behind
  for empty_dir in \
    "$USER_HOME/.config/pcmanfm/LXDE-pi" \
    "$USER_HOME/.config/pcmanfm/default" \
    "$USER_HOME/.config/pcmanfm" \
    "$USER_HOME/.config/labwc" \
    "$USER_HOME/.config/lxsession/LXDE-pi" \
    "$USER_HOME/.config/lxsession"; do
    run_root rmdir "$empty_dir" 2>/dev/null || true
  done
fi

# ---------------------------------------------------------------------------
# [5/6] Remove CLI symlink, Piper TTS binary, and data directory
# ---------------------------------------------------------------------------
echo "==> [5/6] Removing CLI symlink, Piper binary, and data files..."
run_root rm -f /usr/local/bin/jukepi

if [[ "$KEEP_PIPER" -eq 0 ]]; then
  run_root rm -rf "${JUKEPI_PIPER_INSTALL_DIR:-/opt/piper}"
else
  echo "    Keeping Piper binary (--keep-piper)."
fi

if [[ -n "$DATA_DIR" && "$DATA_DIR" != "/" && -d "$DATA_DIR" ]]; then
  if [[ "$KEEP_DATA" -eq 1 ]]; then
    run_root rm -rf "${DATA_DIR}/.ota_staging" "${DATA_DIR}/.ota_backup"
    echo "    Kept music/ and alarms/ in ${DATA_DIR} (--keep-data)."
  else
    run_root rm -rf "$DATA_DIR"
    echo "    Removed data directory ${DATA_DIR}."
  fi
fi

# ---------------------------------------------------------------------------
# [6/6] Remove installed application directory (/opt/jukepi)
# ---------------------------------------------------------------------------
echo "==> [6/6] Removing application directory ${APP_DIR}..."
cd /tmp
if [[ -n "$APP_DIR" && "$APP_DIR" != "/" && -d "$APP_DIR" ]]; then
  run_root rm -rf "$APP_DIR"
fi

echo ""
echo "==> JukePI has been completely uninstalled."
if [[ "$AUTO_REBOOT" -eq 1 ]]; then
  echo "    Rebooting now..."
  run_root systemctl reboot
else
  echo "    Please reboot to restore the desktop panel and boot console:"
  echo "      sudo reboot"
fi
