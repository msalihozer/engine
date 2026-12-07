#!/usr/bin/env bash
# Generates a secure .env file with strong random passwords and role-separated API keys.
# Usage: bash generate-env.sh [--force]

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ENV_FILE="${SCRIPT_DIR}/.env"

if [[ -f "${ENV_FILE}" && "${1:-}" != "--force" ]]; then
  echo "[!] ${ENV_FILE} zaten mevcut. Uzerine yazmak icin '--force' parametresi verin."
  exit 1
fi

rand_hex() {
  if command -v openssl >/dev/null 2>&1; then
    openssl rand -hex "$1"
  else
    python3 -c "import secrets; print(secrets.token_hex($1))"
  fi
}

PG_PASS="$(rand_hex 24)"
ADMIN_KEY="adm_$(rand_hex 28)"
CTRL_KEY="ctl_$(rand_hex 28)"
XFER_KEY="xfr_$(rand_hex 28)"
WEB_KEY="web_$(rand_hex 28)"

cat > "${ENV_FILE}" <<EOF
# Auto-generated on $(date -Iseconds) — DO NOT COMMIT TO GIT
POSTGRES_DB=broadcast_ops
POSTGRES_USER=broadcast_ops
POSTGRES_PASSWORD=${PG_PASS}
POSTGRES_LOCAL_PORT=5432

API_PORT=8090
LOG_LEVEL=INFO
CORS_ORIGINS=*

LEASE_SECONDS=30
DEVICE_OFFLINE_SECONDS=25
WATCHDOG_INTERVAL_SECONDS=5
TRANSFER_MAX_ATTEMPTS=5

ADMIN_API_KEY=${ADMIN_KEY}
CONTROLLER_API_KEY=${CTRL_KEY}
TRANSFER_API_KEY=${XFER_KEY}
WEB_READ_API_KEY=${WEB_KEY}
EOF

chmod 600 "${ENV_FILE}"

echo "[OK] ${ENV_FILE} olusturuldu (chmod 600)."
echo ""
echo "=== API ANAHTARLARI (Guvenli bir yere not alin) ==="
echo "ADMIN_API_KEY      : ${ADMIN_KEY}"
echo "CONTROLLER_API_KEY : ${CTRL_KEY}"
echo "TRANSFER_API_KEY   : ${XFER_KEY}"
echo "WEB_READ_API_KEY   : ${WEB_KEY}"
echo "==================================================="
