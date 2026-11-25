#!/usr/bin/env bash
# Idempotent Local Root CA + 397-day SAN leaf cert + Caddy HTTPS reverse proxy setup for JoniBox.
set -euo pipefail

CERT_DIR="${JONIBOX_CERT_DIR:-/etc/jonibox/certs}"
ROOT_KEY="${CERT_DIR}/rootCA.key"
ROOT_CRT="${CERT_DIR}/rootCA.crt"
LEAF_KEY="${CERT_DIR}/jonibox.key"
LEAF_CSR="${CERT_DIR}/jonibox.csr"
LEAF_CRT="${CERT_DIR}/jonibox.crt"
LEAF_EXT="${CERT_DIR}/jonibox-leaf.ext"
SAN_RECORD="${CERT_DIR}/san.txt"
CADDYFILE="${JONIBOX_CADDYFILE:-/etc/caddy/Caddyfile}"

TARGET_HOSTNAME="$(hostname -s 2>/dev/null || echo jonibox)"
TARGET_IP=""
RENEW_ONLY=0
NO_CADDY=0
UPSTREAM_PORT="${JONIBOX_API_PORT:-8080}"

while (($# > 0)); do
  case "$1" in
    --ip)
      TARGET_IP="${2:-}"
      shift
      ;;
    --hostname)
      TARGET_HOSTNAME="${2:-jonibox}"
      shift
      ;;
    --renew-only)
      RENEW_ONLY=1
      ;;
    --no-caddy)
      NO_CADDY=1
      ;;
    -h|--help)
      cat <<'USAGE'
Usage: sudo ./scripts/setup_https.sh [OPTIONS]

Idempotently sets up a JoniBox Local Root CA (ECDSA P-256), a 397-day leaf TLS
certificate with SANs (jonibox, jonibox.local, LAN IP), Caddy reverse proxy on :443,
and a monthly systemd renewal timer (jonibox-cert-renew.timer).

Options:
  --ip <LAN_IP>      Explicit Raspberry Pi LAN IPv4 address (auto-detected if omitted)
  --hostname <HOST>  Short hostname (default: current hostname or 'jonibox')
  --renew-only       Only renew leaf certificate if expiring or SAN changed
  --no-caddy         Skip Caddy installation/Caddyfile configuration
  -h, --help         Show this help message and exit
USAGE
      exit 0
      ;;
    *)
      echo "ERROR: Unknown option '$1'" >&2
      exit 1
      ;;
  esac
  shift
done

run_root() {
  if [[ "$(id -u)" -eq 0 ]]; then
    "$@"
  else
    sudo "$@"
  fi
}

detect_lan_ip() {
  local detected=""
  if command -v ip >/dev/null 2>&1; then
    detected="$(ip -4 route get 10.255.255.255 2>/dev/null | awk '{for(i=1;i<=NF;i++) if($i=="src") {print $(i+1); exit}}' || true)"
  fi
  if [[ -z "$detected" ]] && command -v hostname >/dev/null 2>&1; then
    detected="$(hostname -I 2>/dev/null | awk '{print $1}' || true)"
  fi
  echo "$detected"
}

if [[ -z "$TARGET_IP" ]]; then
  TARGET_IP="$(detect_lan_ip)"
fi

if ! command -v openssl >/dev/null 2>&1; then
  echo "==> Installing openssl..."
  run_root env DEBIAN_FRONTEND=noninteractive apt-get update
  run_root env DEBIAN_FRONTEND=noninteractive apt-get install -y openssl
fi

run_root mkdir -p "$CERT_DIR"
run_root chmod 0755 "$CERT_DIR"

# 1. Generate dedicated JoniBox Local Root CA (ECDSA P-256, 10-year validity) if missing.
if [[ ! -f "$ROOT_KEY" || ! -f "$ROOT_CRT" ]]; then
  echo "==> Generating JoniBox Local Root CA (ECDSA P-256, 3650 days)..."
  run_root openssl ecparam -name prime256v1 -genkey -noout -out "$ROOT_KEY"
  run_root chmod 0600 "$ROOT_KEY"
  run_root openssl req -x509 -new -nodes \
    -key "$ROOT_KEY" \
    -sha256 \
    -days 3650 \
    -subj "/CN=JoniBox Local Root CA/O=JoniBox Family Appliance" \
    -addext "basicConstraints=critical,CA:TRUE" \
    -addext "keyUsage=critical,keyCertSign,cRLSign" \
    -addext "subjectKeyIdentifier=hash" \
    -out "$ROOT_CRT"
  run_root chmod 0644 "$ROOT_CRT"
else
  echo "==> JoniBox Local Root CA already exists at $ROOT_CRT."
fi

# 2. Build Subject Alternative Name list (DNS:jonibox, DNS:jonibox.local, LAN IP).
SAN_ENTRIES=("DNS:jonibox" "DNS:jonibox.local" "IP:127.0.0.1")
if [[ -n "$TARGET_HOSTNAME" && "$TARGET_HOSTNAME" != "jonibox" ]]; then
  SAN_ENTRIES+=("DNS:${TARGET_HOSTNAME}" "DNS:${TARGET_HOSTNAME}.local")
fi
if [[ -n "$TARGET_IP" && "$TARGET_IP" != "127.0.0.1" ]]; then
  SAN_ENTRIES+=("IP:${TARGET_IP}")
fi
SAN_LINE="$(IFS=,; echo "${SAN_ENTRIES[*]}")"

NEEDS_LEAF_RENEW=0
if [[ ! -f "$LEAF_KEY" || ! -f "$LEAF_CRT" ]]; then
  NEEDS_LEAF_RENEW=1
elif [[ ! -f "$SAN_RECORD" ]] || [[ "$(cat "$SAN_RECORD" 2>/dev/null || true)" != "$SAN_LINE" ]]; then
  echo "==> SAN configuration changed (${SAN_LINE}); renewing leaf certificate..."
  NEEDS_LEAF_RENEW=1
elif ! openssl x509 -checkend 5184000 -noout -in "$LEAF_CRT" >/dev/null 2>&1; then
  # Renew when fewer than 60 days (5,184,000 s) remain.
  echo "==> Leaf certificate expires within 60 days; renewing..."
  NEEDS_LEAF_RENEW=1
fi

if [[ "$NEEDS_LEAF_RENEW" -eq 1 ]]; then
  echo "==> Issuing 397-day leaf certificate (${SAN_LINE})..."
  TMP_EXT="$(mktemp)"
  cat > "$TMP_EXT" <<EOF
authorityKeyIdentifier=keyid,issuer
basicConstraints=CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth
subjectAltName=${SAN_LINE}
EOF
  run_root install -m 0644 "$TMP_EXT" "$LEAF_EXT"
  rm -f "$TMP_EXT"

  if [[ ! -f "$LEAF_KEY" ]]; then
    run_root openssl ecparam -name prime256v1 -genkey -noout -out "$LEAF_KEY"
    run_root chmod 0600 "$LEAF_KEY"
  fi

  run_root openssl req -new \
    -key "$LEAF_KEY" \
    -subj "/CN=${TARGET_HOSTNAME}.local/O=JoniBox" \
    -out "$LEAF_CSR"

  run_root openssl x509 -req \
    -in "$LEAF_CSR" \
    -CA "$ROOT_CRT" \
    -CAkey "$ROOT_KEY" \
    -CAcreateserial \
    -out "$LEAF_CRT" \
    -days 397 \
    -sha256 \
    -extfile "$LEAF_EXT"

  run_root chmod 0644 "$LEAF_CRT"
  run_root rm -f "$LEAF_CSR"
  printf '%s\n' "$SAN_LINE" | run_root tee "$SAN_RECORD" >/dev/null
  if [[ "$NO_CADDY" -eq 0 ]] && command -v systemctl >/dev/null 2>&1 && systemctl is-active --quiet caddy; then
    run_root systemctl reload caddy || run_root systemctl restart caddy
  fi
else
  echo "==> Leaf certificate at $LEAF_CRT is valid and up to date."
fi

if [[ "$RENEW_ONLY" -eq 1 ]]; then
  exit 0
fi

# 3. Configure Caddy reverse proxy (:443 TLS -> 127.0.0.1:8080; :80 /setup -> HTTP onboarding).
if [[ "$NO_CADDY" -eq 0 ]]; then
  if ! command -v caddy >/dev/null 2>&1; then
    echo "==> Installing Caddy reverse proxy..."
    run_root env DEBIAN_FRONTEND=noninteractive apt-get update
    run_root env DEBIAN_FRONTEND=noninteractive apt-get install -y caddy
  fi

  if getent passwd caddy >/dev/null 2>&1; then
    run_root chgrp caddy "$LEAF_KEY" "$LEAF_CRT" "$ROOT_CRT" || true
    run_root chmod 0640 "$LEAF_KEY" || true
  fi

  TMP_CADDY="$(mktemp)"
  cat > "$TMP_CADDY" <<EOF
:443 {
	tls ${LEAF_CRT} ${LEAF_KEY}
	reverse_proxy 127.0.0.1:${UPSTREAM_PORT}
}

:80 {
	@setup path /setup /setup/* /web/*
	handle @setup {
		reverse_proxy 127.0.0.1:${UPSTREAM_PORT}
	}
	handle {
		redir https://{host}{uri} 308
	}
}
EOF
  run_root mkdir -p "$(dirname "$CADDYFILE")"
  run_root install -m 0644 "$TMP_CADDY" "$CADDYFILE"
  rm -f "$TMP_CADDY"

  if command -v systemctl >/dev/null 2>&1; then
    run_root systemctl enable caddy
    run_root systemctl restart caddy
  fi
fi

# 4. Install monthly systemd renewal timer (jonibox-cert-renew.timer).
SCRIPT_ABS="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/$(basename -- "${BASH_SOURCE[0]}")"
TMP_SVC="$(mktemp)"
cat > "$TMP_SVC" <<EOF
[Unit]
Description=JoniBox Local HTTPS Leaf Certificate Renewal
After=network-online.target

[Service]
Type=oneshot
ExecStart=${SCRIPT_ABS} --renew-only
EOF
run_root install -m 0644 "$TMP_SVC" /etc/systemd/system/jonibox-cert-renew.service
rm -f "$TMP_SVC"

TMP_TIMER="$(mktemp)"
cat > "$TMP_TIMER" <<'EOF'
[Unit]
Description=Monthly renewal check for JoniBox local HTTPS certificate

[Timer]
OnCalendar=monthly
Persistent=true

[Install]
WantedBy=timers.target
EOF
run_root install -m 0644 "$TMP_TIMER" /etc/systemd/system/jonibox-cert-renew.timer
rm -f "$TMP_TIMER"

if command -v systemctl >/dev/null 2>&1; then
  run_root systemctl daemon-reload
  run_root systemctl enable --now jonibox-cert-renew.timer
fi

echo "==> JoniBox Trusted Local HTTPS setup complete."
echo "    Root CA onboarding: http://${TARGET_HOSTNAME}.local/setup (or http://${TARGET_IP:-jonibox.local}:${UPSTREAM_PORT}/setup)"
echo "    Trusted Parent PWA: https://${TARGET_HOSTNAME}.local/"
