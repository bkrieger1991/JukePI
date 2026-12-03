#!/usr/bin/env bash
# jukepi-migration: requires-root
# jukepi-migration: timeout=300
set -euo pipefail

# Installs /usr/local/bin/go-librespot if Spotify playback is enabled in config.json
# and the binary is not yet installed (e.g., boxes provisioned before Phase 8).

APP_DIR="${JUKEPI_APP_DIR:-/opt/jukepi}"
CONFIG_PATH="${JUKEPI_CONFIG_PATH:-${APP_DIR}/config.json}"
JUKEPI_USER="${JUKEPI_USER:-jukepi}"
GO_LIBRESPOT_VERSION="${GO_LIBRESPOT_VERSION:-v0.6.2}"

if [[ -x /usr/local/bin/go-librespot ]]; then
  echo "go-librespot is already installed at /usr/local/bin/go-librespot."
  exit 0
fi

is_spotify_enabled() {
  local cfg="$1"
  [[ -f "$cfg" ]] || return 1

  if command -v jq >/dev/null 2>&1; then
    jq -e '.spotify.enabled == true' "$cfg" >/dev/null 2>&1
    return $?
  fi

  if command -v python3 >/dev/null 2>&1; then
    python3 -c '
import json, sys
try:
    with open(sys.argv[1], "r", encoding="utf-8") as f:
        data = json.load(f)
    sys.exit(0 if isinstance(data, dict) and isinstance(data.get("spotify"), dict) and data["spotify"].get("enabled") is True else 1)
except Exception:
    sys.exit(1)
' "$cfg"
    return $?
  fi

  return 1
}

if ! is_spotify_enabled "$CONFIG_PATH"; then
  echo "Spotify is not enabled in ${CONFIG_PATH}; deferring go-librespot installation."
  exit 75
fi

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
    echo "Unsupported architecture '$ARCH' for go-librespot." >&2
    exit 1
    ;;
esac

SPOTIFY_DIR="${APP_DIR}/spotify"
mkdir -p "$SPOTIFY_DIR"
chmod 0700 "$SPOTIFY_DIR"
if id "$JUKEPI_USER" >/dev/null 2>&1; then
  chown "${JUKEPI_USER}:$(id -gn "$JUKEPI_USER")" "$SPOTIFY_DIR"
fi

GL_TMP="$(mktemp -d)"
trap 'rm -rf "$GL_TMP"' EXIT
GL_URL="https://github.com/devgianlu/go-librespot/releases/download/${GO_LIBRESPOT_VERSION}/${GO_LIBRESPOT_ASSET}"

echo "Installing go-librespot (${GO_LIBRESPOT_VERSION}) from ${GL_URL}..."
curl -fsSL "$GL_URL" -o "${GL_TMP}/${GO_LIBRESPOT_ASSET}"
tar -xzf "${GL_TMP}/${GO_LIBRESPOT_ASSET}" -C "$GL_TMP"
GL_BIN="$(find "$GL_TMP" -maxdepth 2 -type f -name 'go-librespot' | head -n 1)"
if [[ -z "$GL_BIN" ]]; then
  echo "ERROR: go-librespot binary not found inside archive." >&2
  exit 1
fi

install -m 0755 "$GL_BIN" /usr/local/bin/go-librespot
echo "Installed /usr/local/bin/go-librespot (${GO_LIBRESPOT_VERSION})."
