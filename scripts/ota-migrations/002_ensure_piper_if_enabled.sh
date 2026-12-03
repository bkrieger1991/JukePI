#!/usr/bin/env bash
# jukepi-migration: requires-root
# jukepi-migration: timeout=300
set -euo pipefail

# Installs offline Piper TTS (/opt/piper/piper + German ONNX voice model)
# when announcement.enabled == true and announcement.tts_engine == "piper" in config.json.

APP_DIR="${JUKEPI_APP_DIR:-/opt/jukepi}"
CONFIG_PATH="${JUKEPI_CONFIG_PATH:-${APP_DIR}/config.json}"
PIPER_DIR="${JUKEPI_PIPER_DIR:-${APP_DIR}/assets/piper}"
PIPER_INSTALL_DIR="${JUKEPI_PIPER_INSTALL_DIR:-/opt/piper}"
JUKEPI_USER="${JUKEPI_USER:-jukepi}"
PIPER_VOICE="${JUKEPI_PIPER_VOICE:-thorsten}"

has_piper_installed() {
  [[ -x "${PIPER_INSTALL_DIR}/piper" ]] || return 1
  find "$PIPER_DIR" -maxdepth 1 -type f -name '*.onnx' -size +0c 2>/dev/null | grep -q .
}

if has_piper_installed; then
  echo "Piper TTS and voice model are already installed."
  exit 0
fi

is_piper_selected() {
  local cfg="$1"
  [[ -f "$cfg" ]] || return 1

  if command -v jq >/dev/null 2>&1; then
    jq -e '(.announcement.enabled // true) == true and ((.announcement.tts_engine // "") | ascii_downcase) == "piper"' "$cfg" >/dev/null 2>&1
    return $?
  fi

  if command -v python3 >/dev/null 2>&1; then
    python3 -c '
import json, sys
try:
    with open(sys.argv[1], "r", encoding="utf-8") as f:
        data = json.load(f)
    ann = data.get("announcement") if isinstance(data, dict) else None
    enabled = isinstance(ann, dict) and ann.get("enabled", True) is True
    engine = str(ann.get("tts_engine", "")).strip().lower() if isinstance(ann, dict) else ""
    sys.exit(0 if enabled and engine == "piper" else 1)
except Exception:
    sys.exit(1)
' "$cfg"
    return $?
  fi

  return 1
}

if ! is_piper_selected "$CONFIG_PATH"; then
  echo "Piper TTS is not selected in ${CONFIG_PATH}; deferring installation."
  exit 75
fi

SETUP_PIPER="${APP_DIR}/scripts/setup_piper.sh"
if [[ ! -f "$SETUP_PIPER" ]]; then
  echo "ERROR: Piper installer script not found at ${SETUP_PIPER}." >&2
  exit 1
fi

echo "Installing Piper TTS (voice: ${PIPER_VOICE}) on demand..."
env \
  JUKEPI_USER="$JUKEPI_USER" \
  JUKEPI_PIPER_DIR="$PIPER_DIR" \
  JUKEPI_PIPER_INSTALL_DIR="$PIPER_INSTALL_DIR" \
  bash "$SETUP_PIPER" --voice "$PIPER_VOICE"
