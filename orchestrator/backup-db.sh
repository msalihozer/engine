#!/usr/bin/env bash
# Daily PostgreSQL backup script for broadcast_ops_db (keeps last 14 days).
# Cron example (every day at 04:15):
#   15 4 * * * /opt/broadcast-orchestrator/backup-db.sh >> /var/log/broadcast-db-backup.log 2>&1

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BACKUP_DIR="${SCRIPT_DIR}/backups"
mkdir -p "${BACKUP_DIR}"

# Load POSTGRES_USER and POSTGRES_DB from .env if present
if [[ -f "${SCRIPT_DIR}/.env" ]]; then
  set -a
  # shellcheck disable=SC1091
  source "${SCRIPT_DIR}/.env"
  set +a
fi

PG_USER="${POSTGRES_USER:-broadcast_ops}"
PG_DB="${POSTGRES_DB:-broadcast_ops}"
STAMP="$(date +%Y%m%d_%H%M%S)"
OUT_FILE="${BACKUP_DIR}/${PG_DB}_${STAMP}.sql.gz"

docker exec broadcast_ops_db pg_dump -U "${PG_USER}" "${PG_DB}" | gzip > "${OUT_FILE}"
echo "[$(date -Iseconds)] Backup saved: ${OUT_FILE} ($(du -h "${OUT_FILE}" | awk '{print $1}'))"

# Remove backups older than 14 days
find "${BACKUP_DIR}" -name "${PG_DB}_*.sql.gz" -mtime +14 -delete
