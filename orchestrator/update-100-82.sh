#!/usr/bin/env bash
set -euo pipefail

# Semerkand-TV Broadcast Orchestrator v2.0 — 192.168.100.82 Güncelleme Scripti
# Mevcut PostgreSQL verilerine HİÇ dokunmadan v2 tablolarını (users, as_run_events,
# overlay_events, technical_events, system_events) otomatik oluşturur ve API v2.0'ı başlatır.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

echo "=== [1/4] Git güncellemesi çekiliyor ($REPO_ROOT) ==="
git -C "$REPO_ROOT" pull --ff-only origin main

echo "=== [2/4] FastAPI v2.0 imajı derlenip yeniden başlatılıyor (PostgreSQL verisi korunur) ==="
cd "$SCRIPT_DIR"
docker compose up -d --build api

echo "=== [3/4] Servis açılışı bekleniyor ==="
sleep 4
docker compose ps

echo "=== [4/4] Sağlık & v2 Şema Kontrolü ==="
curl -fsS http://127.0.0.1:8090/api/v1/health && echo ""
docker compose logs --tail=25 api | grep -E "V2 broadcast|Orchestrator API|ERROR|Traceback" || true

echo "✓ 192.168.100.82 Orchestrator v2.0 hazır!"
