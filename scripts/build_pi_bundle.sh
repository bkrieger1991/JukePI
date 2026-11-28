#!/usr/bin/env bash
set -euo pipefail

# Build a self-contained JoniBox Raspberry Pi application bundle for direct cloud distribution.
# Usage: scripts/build_pi_bundle.sh [repo_root] [output_dir]

REPO_ROOT="${1:-.}"
OUTPUT_DIR="${2:-cloud/pi-bundle}"

REPO_ROOT="$(cd "$REPO_ROOT" && pwd)"
mkdir -p "$OUTPUT_DIR"
OUTPUT_DIR="$(cd "$OUTPUT_DIR" && pwd)"

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT

STAGE_DIR="$TMP_DIR/stage"
mkdir -p "$STAGE_DIR/scripts" "$STAGE_DIR/music"

normalize_lf() {
    local file="$1"
    local tmp_file="${file}.lf.tmp"
    tr -d '\r' < "$file" > "$tmp_file"
    mv "$tmp_file" "$file"
}

require_path() {
    local rel="$1"
    if [[ ! -e "$REPO_ROOT/$rel" ]]; then
        echo "ERROR: Required runtime path missing: $REPO_ROOT/$rel" >&2
        exit 1
    fi
}

# Verify required runtime sources exist
require_path "jonibox"
require_path "assets"
require_path "Alarms"
require_path "scripts/setup_piper.sh"
require_path "requirements.txt"
require_path "jonibox-install.sh"
require_path "config.json"

# Copy runtime directories
cp -a "$REPO_ROOT/jonibox" "$STAGE_DIR/jonibox"
cp -a "$REPO_ROOT/assets" "$STAGE_DIR/assets"
cp -a "$REPO_ROOT/Alarms" "$STAGE_DIR/Alarms"

# Strip Python bytecode caches and large offline Piper ONNX voice models
find "$STAGE_DIR/jonibox" -type d -name "__pycache__" -exec rm -rf {} +
find "$STAGE_DIR/jonibox" -type f \( -name "*.pyc" -o -name "*.pyo" \) -delete
find "$STAGE_DIR/assets" -type f \( -name "*.onnx" -o -name "*.onnx.json" \) -delete

# Copy runtime scripts and top-level files
cp "$REPO_ROOT/scripts/setup_piper.sh" "$STAGE_DIR/scripts/setup_piper.sh"
cp "$REPO_ROOT/requirements.txt" "$STAGE_DIR/requirements.txt"
cp "$REPO_ROOT/jonibox-install.sh" "$STAGE_DIR/jonibox-install.sh"
cp "$REPO_ROOT/config.json" "$STAGE_DIR/config.json"

# Copy mascot images from music/ (excluding any local album folders)
for mascot in idle_mascot_day.jpg idle_mascot_evening.jpg bedtime_mascot.jpg; do
    if [[ -f "$REPO_ROOT/music/$mascot" ]]; then
        cp "$REPO_ROOT/music/$mascot" "$STAGE_DIR/music/$mascot"
    fi
done

# Normalize LF line endings and executable permissions for shell scripts inside the bundle
for sh_file in "$STAGE_DIR/jonibox-install.sh" "$STAGE_DIR/scripts/setup_piper.sh"; do
    normalize_lf "$sh_file"
    chmod 0755 "$sh_file"
done

# Extract SOFTWARE_VERSION from jonibox/cloud/cloud_client.py
SOFTWARE_VERSION="unknown"
if [[ -f "$REPO_ROOT/jonibox/cloud/cloud_client.py" ]]; then
    extracted="$(grep -E '^SOFTWARE_VERSION' "$REPO_ROOT/jonibox/cloud/cloud_client.py" | head -n 1 | sed -E 's/.*"([^"]+)".*/\1/' || true)"
    if [[ -n "$extracted" ]]; then
        SOFTWARE_VERSION="$extracted"
    fi
fi

# Pack tar.gz archive
BUNDLE_PATH="$OUTPUT_DIR/jonibox-pi-bundle.tar.gz"
SHA256_PATH="$OUTPUT_DIR/jonibox-pi-bundle.sha256"
MANIFEST_PATH="$OUTPUT_DIR/bundle-manifest.json"

tar -czf "$BUNDLE_PATH" -C "$STAGE_DIR" .

# Compute SHA-256 checksum (64-char lowercase hex) and size
if command -v sha256sum >/dev/null 2>&1; then
    BUNDLE_SHA256="$(sha256sum "$BUNDLE_PATH" | awk '{print tolower($1)}')"
elif command -v shasum >/dev/null 2>&1; then
    BUNDLE_SHA256="$(shasum -a 256 "$BUNDLE_PATH" | awk '{print tolower($1)}')"
else
    echo "ERROR: Neither sha256sum nor shasum is available." >&2
    exit 1
fi

BUNDLE_SIZE_BYTES="$(wc -c < "$BUNDLE_PATH" | tr -d '[:space:]')"
BUILT_AT_UTC="$(date -u +"%Y-%m-%dT%H:%M:%SZ")"

printf '%s\n' "$BUNDLE_SHA256" > "$SHA256_PATH"

cat > "$MANIFEST_PATH" <<EOF
{
  "version": "${SOFTWARE_VERSION}",
  "sha256": "${BUNDLE_SHA256}",
  "size_bytes": ${BUNDLE_SIZE_BYTES},
  "built_at_utc": "${BUILT_AT_UTC}"
}
EOF

# Copy bootstrap-pi.sh with guaranteed LF line endings if present in repository
if [[ -f "$REPO_ROOT/scripts/bootstrap-pi.sh" ]]; then
    cp "$REPO_ROOT/scripts/bootstrap-pi.sh" "$OUTPUT_DIR/bootstrap-pi.sh"
    normalize_lf "$OUTPUT_DIR/bootstrap-pi.sh"
    chmod 0755 "$OUTPUT_DIR/bootstrap-pi.sh"
fi

echo "Built Pi bundle: $BUNDLE_PATH (version=$SOFTWARE_VERSION, size=${BUNDLE_SIZE_BYTES} bytes, sha256=$BUNDLE_SHA256)"
