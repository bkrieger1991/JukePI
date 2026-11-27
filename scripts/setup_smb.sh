#!/usr/bin/env bash
# Idempotent Samba [Musik] share & Windows 10/11 compatibility repair script for JoniBox.
set -euo pipefail

JONIBOX_USER="${JONIBOX_USER:-${SUDO_USER:-jonibox}}"
if [[ "$JONIBOX_USER" == "root" ]]; then
  JONIBOX_USER="jonibox"
fi

if ! id "$JONIBOX_USER" >/dev/null 2>&1; then
  echo "ERROR: Target user '$JONIBOX_USER' does not exist." >&2
  exit 1
fi

JONIBOX_GROUP="$(id -gn "$JONIBOX_USER")"
JONIBOX_DIR="${JONIBOX_DIR:-/home/$JONIBOX_USER}"
SMB_PASSWORD="${JONIBOX_SMB_PASSWORD:-jonibox}"
SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

run_root() {
  if [[ "$(id -u)" -eq 0 ]]; then
    "$@"
  else
    sudo "$@"
  fi
}

echo "==> [1/4] Checking Samba packages..."
MISSING_PKGS=()
for pkg in samba avahi-daemon; do
  if [[ "$(dpkg-query -W -f='${Status}\n' "$pkg" 2>/dev/null || true)" != "install ok installed" ]]; then
    MISSING_PKGS+=("$pkg")
  fi
done
if [[ ${#MISSING_PKGS[@]} -gt 0 ]]; then
  run_root env DEBIAN_FRONTEND=noninteractive apt-get update
  run_root env DEBIAN_FRONTEND=noninteractive apt-get install -y "${MISSING_PKGS[@]}"
fi
if [[ "$(dpkg-query -W -f='${Status}\n' wsdd 2>/dev/null || true)" != "install ok installed" ]]; then
  run_root env DEBIAN_FRONTEND=noninteractive apt-get install -y wsdd || true
fi

echo "==> [2/4] Repairing directory permissions on ${JONIBOX_DIR}/music..."
run_root mkdir -p "${JONIBOX_DIR}/music"
run_root chmod 0755 "${JONIBOX_DIR}"
run_root chmod 0777 "${JONIBOX_DIR}/music"
run_root chown -R "${JONIBOX_USER}:${JONIBOX_GROUP}" "${JONIBOX_DIR}/music"

echo "==> [3/4] Updating /etc/samba/smb.conf and Samba user '${JONIBOX_USER}'..."
INSTALL_SH=""
for candidate in "${SCRIPT_DIR}/../jonibox-install.sh" "${JONIBOX_DIR}/jonibox-install.sh"; do
  if [[ -f "$candidate" ]]; then
    INSTALL_SH="$candidate"
    break
  fi
done

if [[ -n "$INSTALL_SH" ]]; then
  export JONIBOX_SOURCE_HELPERS_ONLY=1
  # shellcheck source=/dev/null
  source "$INSTALL_SH"
  unset JONIBOX_SOURCE_HELPERS_ONLY
  ensure_samba_musik_config /etc/samba/smb.conf "${JONIBOX_DIR}/music" "${JONIBOX_USER}" "${JONIBOX_GROUP}"
else
  if [[ -f /etc/samba/smb.conf ]] && [[ ! -f /etc/samba/smb.conf.bak.jonibox ]]; then
    run_root cp -a /etc/samba/smb.conf /etc/samba/smb.conf.bak.jonibox
  fi
  run_root tee /etc/samba/smb.conf >/dev/null <<EOF
[global]
   workgroup = WORKGROUP
   map to guest = Bad User
   guest account = nobody
   server min protocol = SMB2

[Musik]
   comment = JoniBox Musikbibliothek
   path = ${JONIBOX_DIR}/music
   browseable = yes
   writeable = yes
   read only = no
   guest ok = yes
   public = yes
   force user = ${JONIBOX_USER}
   force group = ${JONIBOX_GROUP}
   create mask = 0666
   directory mask = 0777
   force create mode = 0666
   force directory mode = 0777
EOF
fi

printf '%s\n%s\n' "$SMB_PASSWORD" "$SMB_PASSWORD" | run_root smbpasswd -s -a "$JONIBOX_USER" >/dev/null
run_root smbpasswd -e "$JONIBOX_USER" >/dev/null

if command -v testparm >/dev/null 2>&1; then
  run_root testparm -s >/dev/null
fi

echo "==> [4/4] Enabling and restarting Samba / mDNS services..."
run_root systemctl enable smbd avahi-daemon
run_root systemctl restart smbd avahi-daemon
if systemctl list-unit-files nmbd.service >/dev/null 2>&1; then
  run_root systemctl enable nmbd >/dev/null 2>&1 || true
  run_root systemctl restart nmbd || true
fi
if systemctl list-unit-files wsdd.service >/dev/null 2>&1; then
  run_root systemctl enable wsdd >/dev/null 2>&1 || true
  run_root systemctl restart wsdd || true
fi

PI_IP="$(hostname -I 2>/dev/null | awk '{print $1}')"
echo ""
echo "Samba share [Musik] is ready!"
echo "  Windows Explorer: \\\\jonibox\\Musik  or  \\\\${PI_IP:-<PI-IP>}\\Musik"
echo "  Windows Login:    Username=${JONIBOX_USER}   Password=${SMB_PASSWORD}"
