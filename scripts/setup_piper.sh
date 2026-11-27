#!/usr/bin/env bash
# Idempotent offline Piper TTS binary and German voice model installer for JoniBox.
set -euo pipefail

JONIBOX_USER="${JONIBOX_USER:-${SUDO_USER:-jonibox}}"
if [[ "$JONIBOX_USER" == "root" ]]; then
  JONIBOX_USER="jonibox"
fi

INSTALL_DIR="${JONIBOX_PIPER_INSTALL_DIR:-/opt/piper}"
PIPER_DIR="${JONIBOX_PIPER_DIR:-/home/${JONIBOX_USER}/assets/piper}"
PIPER_RELEASE_TAG="${JONIBOX_PIPER_RELEASE_TAG:-2023.11.14-2}"
PIPER_VOICES_REV="${JONIBOX_PIPER_VOICES_REV:-v1.0.0}"
VOICE_CHOICE="thorsten"
FORCE_DOWNLOAD=0

while (($# > 0)); do
  case "$1" in
    --voice)
      VOICE_CHOICE="${2:-thorsten}"
      shift
      ;;
    --piper-dir)
      PIPER_DIR="${2:-$PIPER_DIR}"
      shift
      ;;
    --install-dir)
      INSTALL_DIR="${2:-$INSTALL_DIR}"
      shift
      ;;
    --force)
      FORCE_DOWNLOAD=1
      ;;
    -h|--help)
      cat <<'USAGE'
Usage: sudo ./scripts/setup_piper.sh [OPTIONS]

Installs the offline Piper TTS binary and German ONNX voice models for JoniBox
on Raspberry Pi OS (Debian 12 Bookworm, 32-bit armv7l or 64-bit aarch64).

Options:
  --voice <name>       Voice selection: thorsten (default), kerstin, or both
  --piper-dir <path>   Destination folder for .onnx voice models (default: /home/jonibox/assets/piper)
  --install-dir <path> Destination folder for Piper binary (default: /opt/piper)
  --force              Re-download Piper binary and voice models even if present
  -h, --help           Show this help message and exit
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

case "$VOICE_CHOICE" in
  thorsten|kerstin|both)
    ;;
  *)
    echo "ERROR: Invalid --voice '$VOICE_CHOICE'. Expected 'thorsten', 'kerstin', or 'both'." >&2
    exit 1
    ;;
esac

run_root() {
  if [[ "$(id -u)" -eq 0 ]]; then
    "$@"
  else
    sudo "$@"
  fi
}

has_incompatible_phoneme_map() {
  local json_path="$1"
  [[ -s "$json_path" ]] || return 0
  python3 - "$json_path" <<'PYEOF'
import json
import sys

try:
    with open(sys.argv[1], "r", encoding="utf-8") as handle:
        data = json.load(handle)
    pm = data.get("phoneme_id_map")
    if not isinstance(pm, dict) or not pm:
        sys.exit(0)
    if any(not isinstance(k, str) or len(k) != 1 for k in pm.keys()):
        sys.exit(0)
    sys.exit(1)
except Exception:
    sys.exit(0)
PYEOF
}

ARCH="$(uname -m)"
case "$ARCH" in
  aarch64|arm64)
    PIPER_ARCHIVE="piper_linux_aarch64.tar.gz"
    ;;
  armv7l|armv7*)
    PIPER_ARCHIVE="piper_linux_armv7l.tar.gz"
    ;;
  x86_64)
    PIPER_ARCHIVE="piper_linux_x86_64.tar.gz"
    ;;
  *)
    echo "ERROR: Unsupported architecture '$ARCH' for prebuilt Piper binaries." >&2
    exit 1
    ;;
esac

if ! command -v curl >/dev/null 2>&1; then
  echo "==> Installing curl and ca-certificates..."
  run_root env DEBIAN_FRONTEND=noninteractive apt-get update
  run_root env DEBIAN_FRONTEND=noninteractive apt-get install -y curl ca-certificates
fi

if [[ "$FORCE_DOWNLOAD" -eq 1 || ! -x "${INSTALL_DIR}/piper" ]]; then
  echo "==> Installing Piper binary (${PIPER_RELEASE_TAG} / ${PIPER_ARCHIVE}) into ${INSTALL_DIR}..."
  TMP_DIR="$(mktemp -d)"
  trap 'rm -rf "$TMP_DIR"' EXIT
  PIPER_URL="https://github.com/rhasspy/piper/releases/download/${PIPER_RELEASE_TAG}/${PIPER_ARCHIVE}"
  curl -fsSL "$PIPER_URL" -o "${TMP_DIR}/${PIPER_ARCHIVE}"
  run_root mkdir -p "$INSTALL_DIR"
  run_root tar -xzf "${TMP_DIR}/${PIPER_ARCHIVE}" --strip-components=1 -C "$INSTALL_DIR"
  run_root chmod +x "${INSTALL_DIR}/piper"
else
  echo "==> Piper binary already installed at ${INSTALL_DIR}/piper."
fi

if [[ ! -L /usr/local/bin/piper && ! -e /usr/local/bin/piper ]]; then
  run_root ln -s "${INSTALL_DIR}/piper" /usr/local/bin/piper
elif [[ "$FORCE_DOWNLOAD" -eq 1 && -L /usr/local/bin/piper ]]; then
  run_root ln -sf "${INSTALL_DIR}/piper" /usr/local/bin/piper
fi

download_voice() {
  local model_name="$1"
  local remote_subpath="$2"
  local base_url="https://huggingface.co/rhasspy/piper-voices/resolve/${PIPER_VOICES_REV}/${remote_subpath}"
  local dest_onnx="${PIPER_DIR}/${model_name}.onnx"
  local dest_json="${PIPER_DIR}/${model_name}.onnx.json"
  local need_refresh="$FORCE_DOWNLOAD"

  run_root mkdir -p "$PIPER_DIR"
  if [[ ! -s "$dest_onnx" || ! -s "$dest_json" ]]; then
    need_refresh=1
  elif has_incompatible_phoneme_map "$dest_json"; then
    echo "==> Detected incompatible multi-codepoint phoneme_id_map in ${dest_json}; replacing with ${PIPER_VOICES_REV} voice model..."
    need_refresh=1
  fi

  if [[ "$need_refresh" -eq 1 ]]; then
    echo "==> Downloading ${model_name}.onnx (${PIPER_VOICES_REV})..."
    local tmp_onnx
    tmp_onnx="$(mktemp)"
    curl -fsSL "${base_url}/${model_name}.onnx" -o "$tmp_onnx"
    run_root install -m 0644 "$tmp_onnx" "$dest_onnx"
    rm -f "$tmp_onnx"

    echo "==> Downloading ${model_name}.onnx.json (${PIPER_VOICES_REV})..."
    local tmp_json
    tmp_json="$(mktemp)"
    curl -fsSL "${base_url}/${model_name}.onnx.json" -o "$tmp_json"
    run_root install -m 0644 "$tmp_json" "$dest_json"
    rm -f "$tmp_json"
  else
    echo "==> Voice model already exists and is compatible: ${dest_onnx}"
  fi
}

if [[ "$VOICE_CHOICE" == "thorsten" || "$VOICE_CHOICE" == "both" ]]; then
  download_voice "de_DE-thorsten-medium" "de/de_DE/thorsten/medium"
fi
if [[ "$VOICE_CHOICE" == "kerstin" || "$VOICE_CHOICE" == "both" ]]; then
  download_voice "de_DE-kerstin-low" "de/de_DE/kerstin/low"
fi

if id "$JONIBOX_USER" >/dev/null 2>&1; then
  JONIBOX_GROUP="$(id -gn "$JONIBOX_USER")"
  run_root chown -R "${JONIBOX_USER}:${JONIBOX_GROUP}" "$PIPER_DIR"
fi

TEST_MODEL="${PIPER_DIR}/de_DE-thorsten-medium.onnx"
if [[ ! -s "$TEST_MODEL" ]]; then
  TEST_MODEL="${PIPER_DIR}/de_DE-kerstin-low.onnx"
fi

if [[ -x /usr/local/bin/piper && -s "$TEST_MODEL" ]]; then
  SMOKE_WAV="$(mktemp --suffix=.wav 2>/dev/null || mktemp)"
  SMOKE_ERR=""
  if SMOKE_ERR="$(printf 'Essen ist fertig! Zeit zum Zähneputzen und Schuhe anziehen.\n' | /usr/local/bin/piper --model "$TEST_MODEL" --output_file "$SMOKE_WAV" 2>&1 >/dev/null)" \
    && [[ -s "$SMOKE_WAV" ]] \
    && [[ "$(wc -c < "$SMOKE_WAV")" -gt 44 ]]; then
    echo "==> Piper TTS smoke test succeeded with ${TEST_MODEL}."
  else
    echo "ERROR: Piper smoke test failed with ${TEST_MODEL}:" >&2
    if [[ -n "$SMOKE_ERR" ]]; then
      printf '%s\n' "$SMOKE_ERR" >&2
    fi
    rm -f "$SMOKE_WAV"
    exit 1
  fi
  rm -f "$SMOKE_WAV"
fi

echo "==> Piper TTS setup complete."
