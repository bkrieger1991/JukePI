#!/usr/bin/env bash
set -euo pipefail

# Build a self-contained JukePI Raspberry Pi (.NET 10 + Avalonia linux-arm64) bundle
# for direct cloud distribution and OTA updates.
# Usage: scripts/build_pi_bundle.sh [repo_root] [output_dir] [--prebuilt-bin <dir>]

REPO_ROOT="${1:-.}"
OUTPUT_DIR="${2:-artifacts/pi-bundle}"
PREBUILT_BIN="${3:-}"
if [[ "$PREBUILT_BIN" == "--prebuilt-bin" ]]; then
    PREBUILT_BIN="${4:-}"
fi

REPO_ROOT="$(cd "$REPO_ROOT" && pwd)"
mkdir -p "$OUTPUT_DIR"
OUTPUT_DIR="$(cd "$OUTPUT_DIR" && pwd)"

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT

STAGE_DIR="$TMP_DIR/stage"
mkdir -p "$STAGE_DIR/bin" "$STAGE_DIR/scripts" "$STAGE_DIR/alarms"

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

require_path "src/JukePI.Pi/JukePI.Pi.csproj"
require_path "assets"
require_path "alarms"
require_path "scripts/setup_piper.sh"
require_path "scripts/uninstall.sh"
require_path "jukepi-install.sh"
require_path "config.json"

if [[ -n "$PREBUILT_BIN" ]]; then
    if [[ ! -d "$PREBUILT_BIN" ]]; then
        echo "ERROR: Prebuilt bin directory does not exist: $PREBUILT_BIN" >&2
        exit 1
    fi
    cp -a "$PREBUILT_BIN/." "$STAGE_DIR/bin/"
else
    dotnet publish "$REPO_ROOT/src/JukePI.Pi/JukePI.Pi.csproj" \
        -c Release \
        -r linux-arm64 \
        --self-contained true \
        -o "$STAGE_DIR/bin"
fi

# Ensure consolidated standard images, default config.json, and version.txt (derived from JukePI.Pi.csproj) are present in bin/
mkdir -p "$STAGE_DIR/bin/assets"
cp -a "$REPO_ROOT/assets/." "$STAGE_DIR/bin/assets/"
cp "$REPO_ROOT/config.json" "$STAGE_DIR/bin/config.json"

CSPROJ_PATH="$REPO_ROOT/src/JukePI.Pi/JukePI.Pi.csproj"
SOFTWARE_VERSION="$(tr -d '\r' < "$CSPROJ_PATH" | sed -nE 's|^[[:space:]]*<Version>([^<]+)</Version>[[:space:]]*$|\1|p' | head -n 1 | awk '{$1=$1; print}')"
if [[ -z "$SOFTWARE_VERSION" ]]; then
    echo "ERROR: Could not extract <Version> from $CSPROJ_PATH" >&2
    exit 1
fi
printf '%s\n' "$SOFTWARE_VERSION" > "$STAGE_DIR/bin/version.txt"

# Strip any accidentally bundled Piper ONNX models to keep OTA/setup bundle lightweight
find "$STAGE_DIR/bin/assets" -type f \( -name "*.onnx" -o -name "*.onnx.json" \) -delete

cp -a "$REPO_ROOT/alarms/." "$STAGE_DIR/alarms/"
cp "$REPO_ROOT/scripts/setup_piper.sh" "$STAGE_DIR/scripts/setup_piper.sh"
cp "$REPO_ROOT/scripts/uninstall.sh" "$STAGE_DIR/scripts/uninstall.sh"
cp "$REPO_ROOT/jukepi-install.sh" "$STAGE_DIR/jukepi-install.sh"

for sh_file in "$STAGE_DIR/jukepi-install.sh" "$STAGE_DIR/scripts/setup_piper.sh" "$STAGE_DIR/scripts/uninstall.sh"; do
    normalize_lf "$sh_file"
    chmod 0755 "$sh_file"
done

if [[ -d "$REPO_ROOT/scripts/ota-migrations" ]]; then
    mkdir -p "$STAGE_DIR/scripts/ota-migrations"
    while IFS= read -r -d '' mig_file; do
        mig_name="$(basename "$mig_file")"
        cp "$mig_file" "$STAGE_DIR/scripts/ota-migrations/$mig_name"
        normalize_lf "$STAGE_DIR/scripts/ota-migrations/$mig_name"
        chmod 0755 "$STAGE_DIR/scripts/ota-migrations/$mig_name"
    done < <(find "$REPO_ROOT/scripts/ota-migrations" -maxdepth 1 -type f -name '*.sh' -print0)
fi

chmod 0755 "$STAGE_DIR/bin/JukePI.Pi" 2>/dev/null || true

BUNDLE_PATH="$OUTPUT_DIR/jukepi-pi-bundle.tar.gz"
SHA256_PATH="$OUTPUT_DIR/jukepi-pi-bundle.sha256"
MANIFEST_PATH="$OUTPUT_DIR/bundle-manifest.json"

tar -czf "$BUNDLE_PATH" -C "$STAGE_DIR" .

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

if [[ -f "$REPO_ROOT/scripts/bootstrap-pi.sh" ]]; then
    cp "$REPO_ROOT/scripts/bootstrap-pi.sh" "$OUTPUT_DIR/bootstrap-pi.sh"
    normalize_lf "$OUTPUT_DIR/bootstrap-pi.sh"
    chmod 0755 "$OUTPUT_DIR/bootstrap-pi.sh"
fi

echo "Built Pi bundle: $BUNDLE_PATH (version=$SOFTWARE_VERSION, size=${BUNDLE_SIZE_BYTES} bytes, sha256=$BUNDLE_SHA256)"
