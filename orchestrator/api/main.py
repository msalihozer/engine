"""
Broadcast Playout Orchestrator & Transfer Pipeline API
Target host: 192.168.100.82 (Docker, port 8090)

Provides:
- Role-based API key security (admin / controller / transfer / web)
- PostgreSQL 16 persistence (devices, versioned daily playlists, as-run items,
  crash-safe lease-based transfer queue, immutable audit logs)
- 5-second background watchdog for stale transfer leases, retry scheduling,
  and offline device detection
- Real-time WebSocket event stream for MCR Controller and Web Portal
"""

from __future__ import annotations

import asyncio
import contextlib
import hashlib
import hmac
import json
import logging
import os
from contextlib import asynccontextmanager
from datetime import date, datetime, timedelta, timezone
from typing import Any, Optional

import asyncpg
from fastapi import (
    Depends,
    FastAPI,
    Header,
    HTTPException,
    Query,
    Request,
    WebSocket,
    WebSocketDisconnect,
    status,
)
from fastapi.middleware.cors import CORSMiddleware
from pydantic import BaseModel, Field

from v2_logging import ensure_v2_schema, register_v2_routes

# ---------------------------------------------------------------------------
# Logging & Configuration
# ---------------------------------------------------------------------------
logging.basicConfig(
    level=os.getenv("LOG_LEVEL", "INFO").upper(),
    format="%(asctime)s [%(levelname)s] %(name)s: %(message)s",
)
logger = logging.getLogger("orchestrator")

DATABASE_URL = os.getenv(
    "DATABASE_URL",
    "postgresql://broadcast_ops:change_me@db:5432/broadcast_ops",
)
LEASE_SECONDS_DEFAULT = int(os.getenv("LEASE_SECONDS", "30"))
DEVICE_OFFLINE_SECONDS = int(os.getenv("DEVICE_OFFLINE_SECONDS", "25"))
WATCHDOG_INTERVAL_SECONDS = int(os.getenv("WATCHDOG_INTERVAL_SECONDS", "5"))
DEFAULT_MAX_ATTEMPTS = int(os.getenv("TRANSFER_MAX_ATTEMPTS", "5"))

CORS_ORIGINS_RAW = os.getenv("CORS_ORIGINS", "*").strip()
CORS_ORIGINS = (
    ["*"]
    if CORS_ORIGINS_RAW == "*"
    else [o.strip() for o in CORS_ORIGINS_RAW.split(",") if o.strip()]
)

ROLE_KEYS: dict[str, str] = {
    "admin": os.getenv("ADMIN_API_KEY", "").strip(),
    "controller": os.getenv("CONTROLLER_API_KEY", "").strip(),
    "transfer": os.getenv("TRANSFER_API_KEY", "").strip(),
    "web": os.getenv("WEB_READ_API_KEY", "").strip(),
}

ACTIVE_TRANSFER_STATUSES = (
    "QUEUED",
    "CLAIMED",
    "COPYING",
    "VERIFYING",
    "FAILED_RETRY",
    "DEFERRED_ON_AIR",
)

# ---------------------------------------------------------------------------
# Global Runtime State (single uvicorn worker)
# ---------------------------------------------------------------------------
db_pool: Optional[asyncpg.Pool] = None
watchdog_task: Optional[asyncio.Task[None]] = None


class ConnectionManager:
    """In-memory WebSocket broadcaster for live Controller & Web Portal updates."""

    def __init__(self) -> None:
        self._connections: set[WebSocket] = set()
        self._lock = asyncio.Lock()

    async def connect(self, ws: WebSocket) -> None:
        await ws.accept()
        async with self._lock:
            self._connections.add(ws)

    async def disconnect(self, ws: WebSocket) -> None:
        async with self._lock:
            self._connections.discard(ws)

    async def broadcast(self, event_type: str, data: Any) -> None:
        if not self._connections:
            return
        payload = json.dumps(
            {
                "type": event_type,
                "ts": datetime.now(timezone.utc).isoformat(),
                "data": _serialize(data),
            },
            ensure_ascii=False,
        )
        async with self._lock:
            targets = list(self._connections)
        dead: list[WebSocket] = []
        for ws in targets:
            try:
                await asyncio.wait_for(ws.send_text(payload), timeout=2.0)
            except Exception:
                dead.append(ws)
        if dead:
            async with self._lock:
                for ws in dead:
                    self._connections.discard(ws)

    @property
    def client_count(self) -> int:
        return len(self._connections)


ws_hub = ConnectionManager()


# ---------------------------------------------------------------------------
# Serialization & DB Helpers
# ---------------------------------------------------------------------------
def _serialize(obj: Any) -> Any:
    if isinstance(obj, datetime):
        return obj.isoformat()
    if isinstance(obj, date):
        return obj.isoformat()
    if isinstance(obj, dict):
        return {k: _serialize(v) for k, v in obj.items()}
    if isinstance(obj, (list, tuple)):
        return [_serialize(v) for v in obj]
    return obj


def _row_to_dict(row: Optional[asyncpg.Record]) -> Optional[dict[str, Any]]:
    if row is None:
        return None
    return _serialize(dict(row))


def _rows_to_list(rows: list[asyncpg.Record]) -> list[dict[str, Any]]:
    return [_serialize(dict(r)) for r in rows]


async def _init_pg_connection(conn: asyncpg.Connection) -> None:
    await conn.set_type_codec(
        "jsonb", encoder=json.dumps, decoder=json.loads, schema="pg_catalog"
    )
    await conn.set_type_codec(
        "json", encoder=json.dumps, decoder=json.loads, schema="pg_catalog"
    )


def _get_pool() -> asyncpg.Pool:
    if db_pool is None:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="Database pool is not initialized",
        )
    return db_pool


def _client_ip(request: Request) -> str:
    xff = request.headers.get("x-forwarded-for", "").strip()
    if xff:
        return xff.split(",")[0].strip()
    return request.client.host if request.client else ""


def _resolve_role(api_key: Optional[str]) -> Optional[str]:
    if not api_key:
        return None
    key = api_key.strip()
    if not key:
        return None
    for role, expected in ROLE_KEYS.items():
        if expected and hmac.compare_digest(key, expected):
            return role
    return None


class AuthContext(BaseModel):
    role: str
    actor_user: str = ""
    actor_device: str = ""
    service_node: str = ""
    actor_ip: str = ""


async def write_audit(
    conn: asyncpg.Connection | asyncpg.Pool,
    *,
    severity: str,
    category: str,
    action: str,
    message: str,
    actor_user: str = "",
    actor_device: str = "",
    actor_ip: str = "",
    service_node: str = "",
    target_device: str = "",
    ref_playlist_id: Optional[int] = None,
    ref_job_id: Optional[int] = None,
    details: Optional[dict[str, Any]] = None,
    broadcast: bool = True,
) -> Optional[dict[str, Any]]:
    row = await conn.fetchrow(
        """
        INSERT INTO audit_logs (
            severity, category, action, actor_user, actor_device, actor_ip,
            service_node, target_device, ref_playlist_id, ref_job_id,
            message, details_json
        )
        VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)
        RETURNING *
        """,
        severity.upper(),
        category.upper(),
        action.upper(),
        actor_user,
        actor_device,
        actor_ip,
        service_node,
        target_device,
        ref_playlist_id,
        ref_job_id,
        message,
        details or {},
    )
    entry = _row_to_dict(row)
    if broadcast and entry:
        await ws_hub.broadcast("audit.created", entry)
    return entry


def require_roles(*allowed_roles: str):
    async def _dependency(
        request: Request,
        x_api_key: Optional[str] = Header(default=None, alias="X-API-Key"),
        x_actor_user: str = Header(default="", alias="X-Actor-User"),
        x_actor_device: str = Header(default="", alias="X-Actor-Device"),
        x_service_node: str = Header(default="", alias="X-Service-Node"),
    ) -> AuthContext:
        ip = _client_ip(request)
        role = _resolve_role(x_api_key)
        if role is None:
            with contextlib.suppress(Exception):
                if db_pool is not None:
                    await write_audit(
                        db_pool,
                        severity="WARN",
                        category="SECURITY",
                        action="AUTH_FAILED",
                        actor_user=x_actor_user,
                        actor_device=x_actor_device,
                        actor_ip=ip,
                        message=f"Rejected unauthorized request to {request.method} {request.url.path}",
                        details={"method": request.method, "path": request.url.path},
                        broadcast=False,
                    )
            raise HTTPException(
                status_code=status.HTTP_401_UNAUTHORIZED,
                detail="Invalid or missing X-API-Key",
            )
        if role != "admin" and role not in allowed_roles:
            with contextlib.suppress(Exception):
                if db_pool is not None:
                    await write_audit(
                        db_pool,
                        severity="WARN",
                        category="SECURITY",
                        action="AUTH_FORBIDDEN",
                        actor_user=x_actor_user,
                        actor_device=x_actor_device,
                        actor_ip=ip,
                        message=f"Role '{role}' forbidden on {request.method} {request.url.path}",
                        details={"role": role, "allowed": list(allowed_roles)},
                        broadcast=False,
                    )
            raise HTTPException(
                status_code=status.HTTP_403_FORBIDDEN,
                detail=f"Role '{role}' is not permitted for this endpoint",
            )
        return AuthContext(
            role=role,
            actor_user=x_actor_user.strip(),
            actor_device=x_actor_device.strip(),
            service_node=x_service_node.strip(),
            actor_ip=ip,
        )

    return Depends(_dependency)


# ---------------------------------------------------------------------------
# Background Watchdog (Lease Recovery + Retry Promotion + Offline Detection)
# ---------------------------------------------------------------------------
async def _run_watchdog_tick() -> None:
    if db_pool is None:
        return
    async with db_pool.acquire() as conn:
        # 1. Recover expired transfer leases (worker crashed / network drop)
        expired_jobs = await conn.fetch(
            """
            SELECT id, playlist_id, broadcast_date, channel_code, target_device_id,
                   lpl_file_id, target_file_name, worker_node, attempt_count, max_attempts
            FROM transfer_jobs
            WHERE status IN ('CLAIMED', 'COPYING', 'VERIFYING')
              AND lease_expires_at IS NOT NULL
              AND lease_expires_at < NOW()
            ORDER BY id ASC
            """
        )
        for job in expired_jobs:
            job_id = job["id"]
            attempts = job["attempt_count"]
            max_attempts = job["max_attempts"]
            prev_worker = job["worker_node"]
            if attempts >= max_attempts:
                err = (
                    f"Transfer lease expired on worker '{prev_worker}' after "
                    f"{attempts}/{max_attempts} attempts — moved to DEAD_LETTER"
                )
                updated = await conn.fetchrow(
                    """
                    UPDATE transfer_jobs
                    SET status = 'DEAD_LETTER',
                        worker_node = '',
                        lease_expires_at = NULL,
                        speed_mbps = 0,
                        last_error = $2,
                        updated_at = NOW()
                    WHERE id = $1
                      AND status IN ('CLAIMED', 'COPYING', 'VERIFYING')
                    RETURNING *
                    """,
                    job_id,
                    err,
                )
                if updated:
                    if job["playlist_id"]:
                        await conn.execute(
                            """
                            UPDATE playlist_items
                            SET file_status = 'ERROR',
                                last_error = $3,
                                updated_at = NOW()
                            WHERE playlist_id = $1
                              AND lpl_file_id = $2
                              AND file_status <> 'READY'
                            """,
                            job["playlist_id"],
                            job["lpl_file_id"],
                            err,
                        )
                    await write_audit(
                        conn,
                        severity="ERROR",
                        category="WATCHDOG",
                        action="LEASE_EXPIRED_DEAD_LETTER",
                        service_node="orchestrator-watchdog",
                        target_device=job["target_device_id"],
                        ref_playlist_id=job["playlist_id"],
                        ref_job_id=job_id,
                        message=err,
                        details={
                            "file": job["target_file_name"],
                            "previous_worker": prev_worker,
                            "attempts": attempts,
                        },
                    )
                    await ws_hub.broadcast("transfer.updated", _row_to_dict(updated))
                    await ws_hub.broadcast(
                        "watchdog.alert",
                        {"severity": "ERROR", "job_id": job_id, "message": err},
                    )
            else:
                backoff_sec = min(120, 15 * (2 ** max(0, attempts - 1)))
                err = (
                    f"Transfer lease expired on worker '{prev_worker}' "
                    f"(attempt {attempts}/{max_attempts}); retry in {backoff_sec}s"
                )
                updated = await conn.fetchrow(
                    """
                    UPDATE transfer_jobs
                    SET status = 'FAILED_RETRY',
                        worker_node = '',
                        lease_expires_at = NULL,
                        next_retry_at = NOW() + ($2 || ' seconds')::interval,
                        speed_mbps = 0,
                        last_error = $3,
                        updated_at = NOW()
                    WHERE id = $1
                      AND status IN ('CLAIMED', 'COPYING', 'VERIFYING')
                    RETURNING *
                    """,
                    job_id,
                    str(backoff_sec),
                    err,
                )
                if updated:
                    await write_audit(
                        conn,
                        severity="WARN",
                        category="WATCHDOG",
                        action="LEASE_EXPIRED_RETRY",
                        service_node="orchestrator-watchdog",
                        target_device=job["target_device_id"],
                        ref_playlist_id=job["playlist_id"],
                        ref_job_id=job_id,
                        message=err,
                        details={
                            "file": job["target_file_name"],
                            "previous_worker": prev_worker,
                            "backoff_sec": backoff_sec,
                        },
                    )
                    await ws_hub.broadcast("transfer.updated", _row_to_dict(updated))

        # 2. Promote retry-ready and deferred-on-air jobs back to QUEUED
        requeued = await conn.fetch(
            """
            UPDATE transfer_jobs
            SET status = 'QUEUED',
                next_retry_at = NULL,
                updated_at = NOW()
            WHERE status IN ('FAILED_RETRY', 'DEFERRED_ON_AIR')
              AND (next_retry_at IS NULL OR next_retry_at <= NOW())
            RETURNING *
            """
        )
        for row in requeued:
            await ws_hub.broadcast("transfer.updated", _row_to_dict(row))

        # 3. Mark silent devices OFFLINE
        offline_devices = await conn.fetch(
            """
            UPDATE devices
            SET status = 'OFFLINE',
                updated_at = NOW()
            WHERE active = TRUE
              AND status <> 'OFFLINE'
              AND last_seen_at IS NOT NULL
              AND last_seen_at < NOW() - ($1 || ' seconds')::interval
            RETURNING *
            """,
            str(DEVICE_OFFLINE_SECONDS),
        )
        for dev in offline_devices:
            msg = (
                f"Device '{dev['device_id']}' ({dev['display_name']}) marked OFFLINE "
                f"(no heartbeat for >{DEVICE_OFFLINE_SECONDS}s)"
            )
            await write_audit(
                conn,
                severity="WARN",
                category="WATCHDOG",
                action="DEVICE_OFFLINE",
                service_node="orchestrator-watchdog",
                target_device=dev["device_id"],
                message=msg,
                details={"ip": dev["ip_address"], "device_type": dev["device_type"]},
            )
            await ws_hub.broadcast("device.updated", _row_to_dict(dev))


async def _watchdog_loop() -> None:
    logger.info(
        "Watchdog started (interval=%ss, lease=%ss, offline=%ss)",
        WATCHDOG_INTERVAL_SECONDS,
        LEASE_SECONDS_DEFAULT,
        DEVICE_OFFLINE_SECONDS,
    )
    while True:
        try:
            await _run_watchdog_tick()
        except asyncio.CancelledError:
            raise
        except Exception as exc:
            logger.exception("Watchdog tick failed: %s", exc)
        await asyncio.sleep(WATCHDOG_INTERVAL_SECONDS)


# ---------------------------------------------------------------------------
# FastAPI Lifespan & App Initialization
# ---------------------------------------------------------------------------
@asynccontextmanager
async def lifespan(_app: FastAPI):
    global db_pool, watchdog_task
    missing_keys = [r for r, k in ROLE_KEYS.items() if not k]
    if missing_keys:
        logger.warning(
            "API keys not configured for roles: %s (those roles cannot authenticate)",
            ", ".join(missing_keys),
        )
    db_pool = await asyncpg.create_pool(
        dsn=DATABASE_URL,
        min_size=2,
        max_size=15,
        init=_init_pg_connection,
        command_timeout=15,
    )
    await ensure_v2_schema(db_pool)
    watchdog_task = asyncio.create_task(_watchdog_loop())
    logger.info("Broadcast Orchestrator API v2.0 started.")
    try:
        yield
    finally:
        if watchdog_task:
            watchdog_task.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await watchdog_task
        if db_pool:
            await db_pool.close()
        logger.info("Broadcast Orchestrator API shut down cleanly.")


app = FastAPI(
    title="Semerkand Broadcast Playout Orchestrator API",
    version="2.0.0",
    description=(
        "Centralized daily playlist sync, crash-safe file transfer queue, "
        "As-Run logging, and device health monitoring for MCR & Web Portal."
    ),
    lifespan=lifespan,
)

app.add_middleware(
    CORSMiddleware,
    allow_origins=CORS_ORIGINS,
    allow_credentials=False,
    allow_methods=["GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"],
    allow_headers=["*"],
)


# ---------------------------------------------------------------------------
# Request / Response Models
# ---------------------------------------------------------------------------
class DeviceHeartbeatIn(BaseModel):
    device_id: str = Field(..., min_length=2, max_length=80)
    display_name: Optional[str] = None
    device_type: Optional[str] = None  # ENGINE | TRANSFER_SERVICE | CONTROLLER
    role: Optional[str] = None  # MASTER | BACKUP | WORKER | OPERATOR
    channel_code: Optional[str] = None
    ip_address: Optional[str] = None
    control_port: Optional[int] = None
    target_clips_unc: Optional[str] = None
    sdi_channel: Optional[int] = None
    status: str = Field(default="ONLINE")  # ONLINE | DEGRADED
    telemetry: dict[str, Any] = Field(default_factory=dict)


class DeviceRegisterIn(BaseModel):
    device_id: str = Field(..., min_length=2, max_length=80)
    display_name: str
    device_type: str = Field(..., pattern="^(ENGINE|TRANSFER_SERVICE|CONTROLLER)$")
    role: str = Field(default="BACKUP")
    channel_code: str = Field(default="Semerkand_HD")
    ip_address: str
    control_port: int = 9550
    target_clips_unc: str = ""
    sdi_channel: int = 1
    active: bool = True


class PlaylistItemIn(BaseModel):
    order_no: int
    start_time: str = ""
    end_time: str = ""
    duration_sec: int = 0
    row_type: str = "PROGRAM"
    title: str
    program_title: str = ""
    category: str = ""
    lpl_file_id: str
    logo_name: str = ""
    mam_file_id: Optional[int] = None
    physical_file_name: str = ""
    smb_highres_path: str = ""
    expected_size_bytes: int = 0
    codec: str = ""
    resolution: str = ""
    file_status: str = "UNKNOWN"


class PlaylistSyncIn(BaseModel):
    broadcast_date: date
    channel_code: str = Field(..., min_length=2, max_length=64)
    channel_name: str = ""
    list_code: str = "A"
    source_dir: str = ""
    manifest_file_name: str = ""
    manifest_sha256: str = ""
    published_by: str = ""
    items: list[PlaylistItemIn] = Field(default_factory=list)


class PlaylistItemStatusIn(BaseModel):
    file_status: Optional[str] = None
    playout_status: Optional[str] = None
    actual_aired_at: Optional[datetime] = None
    aired_frames: Optional[int] = None
    last_error: Optional[str] = None


class TransferFileIn(BaseModel):
    lpl_file_id: str
    target_file_name: Optional[str] = None
    mam_file_id: Optional[int] = None
    source_path_hint: str = ""
    dest_path: str = ""
    priority_air_time: str = "23:59:59"
    expected_size_bytes: int = 0
    force: bool = False


class TransferEnqueueIn(BaseModel):
    playlist_id: Optional[int] = None
    broadcast_date: date
    channel_code: str = "Semerkand_HD"
    target_device_ids: list[str] = Field(default_factory=list)
    files: list[TransferFileIn] = Field(..., min_length=1)


class TransferClaimIn(BaseModel):
    worker_node: str = Field(..., min_length=2, max_length=80)
    target_device_id: Optional[str] = None
    max_jobs: int = Field(default=1, ge=1, le=4)
    lease_seconds: int = Field(default=LEASE_SECONDS_DEFAULT, ge=10, le=300)


class TransferProgressIn(BaseModel):
    worker_node: str
    status: str = Field(default="COPYING", pattern="^(COPYING|VERIFYING)$")
    resolved_source_path: Optional[str] = None
    dest_path: Optional[str] = None
    bytes_copied: int = Field(default=0, ge=0)
    total_bytes: int = Field(default=0, ge=0)
    speed_mbps: float = Field(default=0.0, ge=0.0)
    lease_seconds: int = Field(default=LEASE_SECONDS_DEFAULT, ge=10, le=300)


class TransferCompleteIn(BaseModel):
    worker_node: str
    status: str = Field(default="COMPLETED", pattern="^(COMPLETED|ALREADY_EXISTS)$")
    resolved_source_path: str = ""
    dest_path: str = ""
    total_bytes: int = Field(default=0, ge=0)
    source_sample_sha256: str = ""
    dest_sample_sha256: str = ""
    engine_probe_ok: bool = False
    note: str = ""


class TransferFailIn(BaseModel):
    worker_node: str
    error_message: str
    deferred_on_air: bool = False
    permanent: bool = False
    retry_after_seconds: Optional[int] = Field(default=None, ge=5, le=3600)


class AuditCreateIn(BaseModel):
    severity: str = Field(default="INFO", pattern="^(INFO|WARN|ERROR|CRITICAL)$")
    category: str = Field(
        default="SYSTEM", pattern="^(PLAYLIST|TRANSFER|ENGINE|SECURITY|WATCHDOG|SYSTEM)$"
    )
    action: str = Field(..., min_length=2, max_length=80)
    target_device: str = ""
    ref_playlist_id: Optional[int] = None
    ref_job_id: Optional[int] = None
    message: str
    details: dict[str, Any] = Field(default_factory=dict)


# ---------------------------------------------------------------------------
# Health & Overview Endpoints
# ---------------------------------------------------------------------------
@app.get("/api/v1/health", tags=["Health"])
async def health_check():
    pool = _get_pool()
    try:
        async with pool.acquire() as conn:
            await conn.fetchval("SELECT 1")
    except Exception as exc:
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail=f"Database unreachable: {exc}",
        ) from exc
    return {
        "status": "ok",
        "db": "ok",
        "ws_clients": ws_hub.client_count,
        "server_time": datetime.now(timezone.utc).isoformat(),
    }


@app.get("/api/v1/health/overview", tags=["Monitoring"])
async def health_overview(
    broadcast_date: Optional[date] = Query(default=None),
    _auth: AuthContext = require_roles("admin", "controller", "transfer", "web"),
):
    pool = _get_pool()
    target_date = broadcast_date or date.today()
    async with pool.acquire() as conn:
        devices = _rows_to_list(
            await conn.fetch(
                "SELECT * FROM devices WHERE active = TRUE ORDER BY device_type, role, device_id"
            )
        )
        transfer_counts_rows = await conn.fetch(
            """
            SELECT status, COUNT(*)::int AS cnt
            FROM transfer_jobs
            WHERE broadcast_date = $1
            GROUP BY status
            """,
            target_date,
        )
        transfer_counts = {r["status"]: r["cnt"] for r in transfer_counts_rows}

        active_transfers = _rows_to_list(
            await conn.fetch(
                """
                SELECT * FROM transfer_jobs
                WHERE status IN ('QUEUED', 'CLAIMED', 'COPYING', 'VERIFYING', 'FAILED_RETRY', 'DEFERRED_ON_AIR')
                ORDER BY
                    CASE status
                        WHEN 'COPYING' THEN 1
                        WHEN 'VERIFYING' THEN 2
                        WHEN 'CLAIMED' THEN 3
                        WHEN 'QUEUED' THEN 4
                        WHEN 'DEFERRED_ON_AIR' THEN 5
                        ELSE 6
                    END,
                    priority_air_time ASC,
                    id ASC
                LIMIT 50
                """
            )
        )

        dead_letters = _rows_to_list(
            await conn.fetch(
                """
                SELECT * FROM transfer_jobs
                WHERE status = 'DEAD_LETTER'
                  AND broadcast_date >= $1 - INTERVAL '2 days'
                ORDER BY updated_at DESC
                LIMIT 25
                """,
                target_date,
            )
        )

        playlists = _rows_to_list(
            await conn.fetch(
                """
                SELECT p.*,
                       COUNT(i.id)::int AS item_count,
                       COUNT(*) FILTER (WHERE i.file_status = 'READY')::int AS ready_count,
                       COUNT(*) FILTER (WHERE i.file_status = 'MISSING')::int AS missing_count,
                       COUNT(*) FILTER (WHERE i.file_status = 'TRANSFERRING')::int AS transferring_count,
                       COUNT(*) FILTER (WHERE i.file_status = 'ERROR')::int AS error_count,
                       COUNT(*) FILTER (WHERE i.playout_status = 'DONE')::int AS aired_count
                FROM daily_playlists p
                LEFT JOIN playlist_items i ON i.playlist_id = p.id
                WHERE p.broadcast_date = $1 AND p.is_current = TRUE
                GROUP BY p.id
                ORDER BY p.channel_code, p.list_code
                """,
                target_date,
            )
        )

        recent_alarms = _rows_to_list(
            await conn.fetch(
                """
                SELECT * FROM audit_logs
                WHERE severity IN ('WARN', 'ERROR', 'CRITICAL')
                ORDER BY created_at DESC
                LIMIT 25
                """
            )
        )

    return {
        "server_time": datetime.now(timezone.utc).isoformat(),
        "broadcast_date": target_date.isoformat(),
        "ws_clients": ws_hub.client_count,
        "devices": {
            "total": len(devices),
            "online": sum(1 for d in devices if d["status"] == "ONLINE"),
            "degraded": sum(1 for d in devices if d["status"] == "DEGRADED"),
            "offline": sum(1 for d in devices if d["status"] == "OFFLINE"),
            "items": devices,
        },
        "transfers": {
            "counts": transfer_counts,
            "active": active_transfers,
            "dead_letters": dead_letters,
        },
        "playlists": playlists,
        "recent_alarms": recent_alarms,
    }


# ---------------------------------------------------------------------------
# Devices & Heartbeat Endpoints
# ---------------------------------------------------------------------------
@app.get("/api/v1/devices", tags=["Devices"])
async def list_devices(
    device_type: Optional[str] = Query(default=None),
    channel_code: Optional[str] = Query(default=None),
    active_only: bool = Query(default=True),
    _auth: AuthContext = require_roles("admin", "controller", "transfer", "web"),
):
    pool = _get_pool()
    conditions: list[str] = []
    params: list[Any] = []
    if active_only:
        conditions.append("active = TRUE")
    if device_type:
        params.append(device_type.upper())
        conditions.append(f"device_type = ${len(params)}")
    if channel_code:
        params.append(channel_code)
        conditions.append(f"channel_code = ${len(params)}")
    where_sql = f"WHERE {' AND '.join(conditions)}" if conditions else ""
    async with pool.acquire() as conn:
        rows = await conn.fetch(
            f"SELECT * FROM devices {where_sql} ORDER BY device_type, role, device_id",
            *params,
        )
    return {"devices": _rows_to_list(rows)}


@app.post("/api/v1/devices", tags=["Devices"])
async def register_device(
    body: DeviceRegisterIn,
    auth: AuthContext = require_roles("admin"),
):
    pool = _get_pool()
    async with pool.acquire() as conn:
        row = await conn.fetchrow(
            """
            INSERT INTO devices (
                device_id, display_name, device_type, role, channel_code,
                ip_address, control_port, target_clips_unc, sdi_channel, active
            )
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
            ON CONFLICT (device_id) DO UPDATE SET
                display_name = EXCLUDED.display_name,
                device_type = EXCLUDED.device_type,
                role = EXCLUDED.role,
                channel_code = EXCLUDED.channel_code,
                ip_address = EXCLUDED.ip_address,
                control_port = EXCLUDED.control_port,
                target_clips_unc = EXCLUDED.target_clips_unc,
                sdi_channel = EXCLUDED.sdi_channel,
                active = EXCLUDED.active,
                updated_at = NOW()
            RETURNING *
            """,
            body.device_id,
            body.display_name,
            body.device_type,
            body.role,
            body.channel_code,
            body.ip_address,
            body.control_port,
            body.target_clips_unc,
            body.sdi_channel,
            body.active,
        )
        dev = _row_to_dict(row)
        await write_audit(
            conn,
            severity="INFO",
            category="SYSTEM",
            action="DEVICE_REGISTERED",
            actor_user=auth.actor_user,
            actor_device=auth.actor_device,
            actor_ip=auth.actor_ip,
            target_device=body.device_id,
            message=f"Device '{body.device_id}' ({body.display_name}) registered/updated",
            details={"ip": body.ip_address, "role": body.role, "active": body.active},
        )
    await ws_hub.broadcast("device.updated", dev)
    return {"device": dev}


@app.post("/api/v1/devices/heartbeat", tags=["Devices"])
async def device_heartbeat(
    body: DeviceHeartbeatIn,
    auth: AuthContext = require_roles("admin", "controller", "transfer"),
):
    pool = _get_pool()
    hb_status = body.status.upper()
    if hb_status not in ("ONLINE", "DEGRADED"):
        hb_status = "ONLINE"
    inferred_ip = body.ip_address or auth.actor_ip or "0.0.0.0"

    async with pool.acquire() as conn:
        prev = await conn.fetchrow(
            "SELECT status FROM devices WHERE device_id = $1", body.device_id
        )
        prev_status = prev["status"] if prev else None

        if prev is None:
            row = await conn.fetchrow(
                """
                INSERT INTO devices (
                    device_id, display_name, device_type, role, channel_code,
                    ip_address, control_port, target_clips_unc, sdi_channel,
                    status, last_seen_at, telemetry_json, updated_at
                )
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,NOW(),$11,NOW())
                RETURNING *
                """,
                body.device_id,
                body.display_name or body.device_id,
                (body.device_type or "CONTROLLER").upper(),
                (body.role or "OPERATOR").upper(),
                body.channel_code or "Semerkand_HD",
                inferred_ip,
                body.control_port or 0,
                body.target_clips_unc or "",
                body.sdi_channel or 0,
                hb_status,
                body.telemetry,
            )
        else:
            row = await conn.fetchrow(
                """
                UPDATE devices
                SET display_name = COALESCE(NULLIF($2, ''), display_name),
                    ip_address = COALESCE(NULLIF($3, ''), ip_address),
                    control_port = COALESCE(NULLIF($4, 0), control_port),
                    target_clips_unc = COALESCE(NULLIF($5, ''), target_clips_unc),
                    channel_code = COALESCE(NULLIF($6, ''), channel_code),
                    status = $7,
                    last_seen_at = NOW(),
                    telemetry_json = $8,
                    updated_at = NOW()
                WHERE device_id = $1
                RETURNING *
                """,
                body.device_id,
                body.display_name,
                body.ip_address,
                body.control_port,
                body.target_clips_unc,
                body.channel_code,
                hb_status,
                body.telemetry,
            )

        dev = _row_to_dict(row)
        if prev_status in (None, "OFFLINE") or prev_status != hb_status:
            await write_audit(
                conn,
                severity="WARN" if hb_status == "DEGRADED" else "INFO",
                category="SYSTEM",
                action="DEVICE_STATUS_CHANGED",
                actor_user=auth.actor_user,
                actor_device=auth.actor_device or body.device_id,
                actor_ip=auth.actor_ip,
                service_node=auth.service_node or body.device_id,
                target_device=body.device_id,
                message=f"Device '{body.device_id}' status: {prev_status or 'NEW'} -> {hb_status}",
                details={"telemetry": body.telemetry},
            )
    await ws_hub.broadcast("device.updated", dev)
    return {"device": dev}


# ---------------------------------------------------------------------------
# Daily Playlists & As-Run Tracking Endpoints
# ---------------------------------------------------------------------------
def _compute_items_sha256(items: list[PlaylistItemIn]) -> str:
    canonical = [
        {
            "o": i.order_no,
            "s": i.start_time,
            "d": i.duration_sec,
            "f": i.lpl_file_id,
            "l": i.logo_name,
            "m": i.mam_file_id,
        }
        for i in items
    ]
    raw = json.dumps(canonical, sort_keys=True, ensure_ascii=False).encode("utf-8")
    return hashlib.sha256(raw).hexdigest()


@app.post("/api/v1/playlists/sync", tags=["Playlists"])
async def sync_playlist(
    body: PlaylistSyncIn,
    auth: AuthContext = require_roles("admin", "controller", "transfer"),
):
    pool = _get_pool()
    manifest_hash = body.manifest_sha256.strip() or _compute_items_sha256(body.items)
    unique_files = sorted({i.lpl_file_id for i in body.items if i.lpl_file_id})

    async with pool.acquire() as conn:
        async with conn.transaction():
            current = await conn.fetchrow(
                """
                SELECT * FROM daily_playlists
                WHERE broadcast_date = $1
                  AND channel_code = $2
                  AND list_code = $3
                  AND is_current = TRUE
                ORDER BY version_no DESC
                LIMIT 1
                FOR UPDATE
                """,
                body.broadcast_date,
                body.channel_code,
                body.list_code,
            )

            # Same manifest hash -> refresh observed file_status if given, no version bump
            if current and current["manifest_sha256"] == manifest_hash:
                for item in body.items:
                    if item.file_status and item.file_status != "UNKNOWN":
                        await conn.execute(
                            """
                            UPDATE playlist_items
                            SET file_status = $3, updated_at = NOW()
                            WHERE playlist_id = $1 AND order_no = $2
                              AND file_status <> $3
                            """,
                            current["id"],
                            item.order_no,
                            item.file_status.upper(),
                        )
                await conn.execute(
                    "UPDATE daily_playlists SET updated_at = NOW() WHERE id = $1",
                    current["id"],
                )
                return {
                    "changed": False,
                    "playlist": _row_to_dict(current),
                    "diff": {
                        "previous_version": current["version_no"],
                        "added_files": [],
                        "removed_files": [],
                    },
                }

            prev_version = current["version_no"] if current else 0
            prev_files: set[str] = set()
            if current:
                prev_rows = await conn.fetch(
                    "SELECT DISTINCT lpl_file_id FROM playlist_items WHERE playlist_id = $1",
                    current["id"],
                )
                prev_files = {r["lpl_file_id"] for r in prev_rows}
                await conn.execute(
                    "UPDATE daily_playlists SET is_current = FALSE, updated_at = NOW() WHERE id = $1",
                    current["id"],
                )

            new_files_set = set(unique_files)
            added_files = sorted(new_files_set - prev_files)
            removed_files = sorted(prev_files - new_files_set)

            new_playlist = await conn.fetchrow(
                """
                INSERT INTO daily_playlists (
                    broadcast_date, channel_code, channel_name, list_code,
                    source_dir, manifest_file_name, manifest_sha256,
                    version_no, total_rows, unique_files_count,
                    published_by, loaded_by_user, loaded_by_device, is_current
                )
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,TRUE)
                RETURNING *
                """,
                body.broadcast_date,
                body.channel_code,
                body.channel_name or body.channel_code,
                body.list_code,
                body.source_dir,
                body.manifest_file_name,
                manifest_hash,
                prev_version + 1,
                len(body.items),
                len(unique_files),
                body.published_by,
                auth.actor_user,
                auth.actor_device,
            )

            # Check already-completed master transfers for this date/channel to pre-fill READY
            completed_rows = await conn.fetch(
                """
                SELECT DISTINCT t.lpl_file_id
                FROM transfer_jobs t
                JOIN devices d ON d.device_id = t.target_device_id
                WHERE t.broadcast_date = $1
                  AND t.channel_code = $2
                  AND d.role = 'MASTER'
                  AND t.status IN ('COMPLETED', 'ALREADY_EXISTS')
                """,
                body.broadcast_date,
                body.channel_code,
            )
            already_ready = {r["lpl_file_id"] for r in completed_rows}

            if body.items:
                records = []
                for it in body.items:
                    fstatus = (it.file_status or "UNKNOWN").upper()
                    if fstatus == "UNKNOWN" and it.lpl_file_id in already_ready:
                        fstatus = "READY"
                    records.append(
                        (
                            new_playlist["id"],
                            it.order_no,
                            it.start_time,
                            it.end_time,
                            it.duration_sec,
                            it.row_type,
                            it.title,
                            it.program_title,
                            it.category,
                            it.lpl_file_id,
                            it.logo_name,
                            it.mam_file_id,
                            it.physical_file_name,
                            it.smb_highres_path,
                            it.expected_size_bytes,
                            it.codec,
                            it.resolution,
                            fstatus,
                        )
                    )
                await conn.executemany(
                    """
                    INSERT INTO playlist_items (
                        playlist_id, order_no, start_time, end_time, duration_sec,
                        row_type, title, program_title, category, lpl_file_id,
                        logo_name, mam_file_id, physical_file_name, smb_highres_path,
                        expected_size_bytes, codec, resolution, file_status
                    )
                    VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18)
                    """,
                    records,
                )

            diff_info = {
                "previous_version": prev_version,
                "new_version": prev_version + 1,
                "added_files": added_files,
                "removed_files": removed_files,
            }
            await write_audit(
                conn,
                severity="INFO",
                category="PLAYLIST",
                action="PLAYLIST_SYNCED",
                actor_user=auth.actor_user,
                actor_device=auth.actor_device,
                actor_ip=auth.actor_ip,
                service_node=auth.service_node,
                ref_playlist_id=new_playlist["id"],
                message=(
                    f"Playlist {body.broadcast_date} {body.channel_code} v{prev_version + 1} synced "
                    f"({len(body.items)} rows, {len(unique_files)} unique files; "
                    f"+{len(added_files)}/-{len(removed_files)} diff)"
                ),
                details=diff_info,
            )

    pl_dict = _row_to_dict(new_playlist)
    await ws_hub.broadcast("playlist.synced", {"playlist": pl_dict, "diff": diff_info})
    return {"changed": True, "playlist": pl_dict, "diff": diff_info}


@app.get("/api/v1/playlists", tags=["Playlists"])
async def list_playlists(
    broadcast_date: Optional[date] = Query(default=None),
    channel_code: Optional[str] = Query(default=None),
    current_only: bool = Query(default=True),
    limit: int = Query(default=30, ge=1, le=200),
    _auth: AuthContext = require_roles("admin", "controller", "transfer", "web"),
):
    pool = _get_pool()
    conditions: list[str] = []
    params: list[Any] = []
    if current_only:
        conditions.append("p.is_current = TRUE")
    if broadcast_date:
        params.append(broadcast_date)
        conditions.append(f"p.broadcast_date = ${len(params)}")
    if channel_code:
        params.append(channel_code)
        conditions.append(f"p.channel_code = ${len(params)}")
    params.append(limit)
    where_sql = f"WHERE {' AND '.join(conditions)}" if conditions else ""

    async with pool.acquire() as conn:
        rows = await conn.fetch(
            f"""
            SELECT p.*,
                   COUNT(i.id)::int AS item_count,
                   COUNT(*) FILTER (WHERE i.file_status = 'READY')::int AS ready_count,
                   COUNT(*) FILTER (WHERE i.file_status = 'MISSING')::int AS missing_count,
                   COUNT(*) FILTER (WHERE i.file_status = 'TRANSFERRING')::int AS transferring_count,
                   COUNT(*) FILTER (WHERE i.file_status = 'ERROR')::int AS error_count,
                   COUNT(*) FILTER (WHERE i.playout_status = 'DONE')::int AS aired_count
            FROM daily_playlists p
            LEFT JOIN playlist_items i ON i.playlist_id = p.id
            {where_sql}
            GROUP BY p.id
            ORDER BY p.broadcast_date DESC, p.channel_code ASC, p.version_no DESC
            LIMIT ${len(params)}
            """,
            *params,
        )
    return {"playlists": _rows_to_list(rows)}


@app.get("/api/v1/playlists/{broadcast_date}/{channel_code}", tags=["Playlists"])
async def get_playlist_detail(
    broadcast_date: date,
    channel_code: str,
    list_code: str = Query(default="A"),
    version_no: Optional[int] = Query(default=None),
    _auth: AuthContext = require_roles("admin", "controller", "transfer", "web"),
):
    pool = _get_pool()
    async with pool.acquire() as conn:
        if version_no is not None:
            pl = await conn.fetchrow(
                """
                SELECT * FROM daily_playlists
                WHERE broadcast_date = $1 AND channel_code = $2
                  AND list_code = $3 AND version_no = $4
                """,
                broadcast_date,
                channel_code,
                list_code,
                version_no,
            )
        else:
            pl = await conn.fetchrow(
                """
                SELECT * FROM daily_playlists
                WHERE broadcast_date = $1 AND channel_code = $2
                  AND list_code = $3 AND is_current = TRUE
                ORDER BY version_no DESC
                LIMIT 1
                """,
                broadcast_date,
                channel_code,
                list_code,
            )
        if not pl:
            raise HTTPException(status_code=404, detail="Playlist not found")

        items = _rows_to_list(
            await conn.fetch(
                "SELECT * FROM playlist_items WHERE playlist_id = $1 ORDER BY order_no ASC",
                pl["id"],
            )
        )
        transfers = _rows_to_list(
            await conn.fetch(
                """
                SELECT DISTINCT ON (target_device_id, lpl_file_id) *
                FROM transfer_jobs
                WHERE broadcast_date = $1 AND channel_code = $2
                ORDER BY target_device_id, lpl_file_id, id DESC
                """,
                broadcast_date,
                channel_code,
            )
        )

    transfers_by_file: dict[str, list[dict[str, Any]]] = {}
    for t in transfers:
        transfers_by_file.setdefault(t["lpl_file_id"], []).append(t)
    for item in items:
        item["transfers"] = transfers_by_file.get(item["lpl_file_id"], [])

    return {
        "playlist": _row_to_dict(pl),
        "items": items,
    }


@app.post("/api/v1/playlists/items/{item_id}/status", tags=["Playlists"])
async def update_playlist_item_status(
    item_id: int,
    body: PlaylistItemStatusIn,
    auth: AuthContext = require_roles("admin", "controller", "transfer"),
):
    pool = _get_pool()
    async with pool.acquire() as conn:
        row = await conn.fetchrow(
            """
            UPDATE playlist_items
            SET file_status = COALESCE($2, file_status),
                playout_status = COALESCE($3, playout_status),
                actual_aired_at = COALESCE($4, actual_aired_at),
                aired_frames = COALESCE($5, aired_frames),
                last_error = COALESCE($6, last_error),
                updated_at = NOW()
            WHERE id = $1
            RETURNING *
            """,
            item_id,
            body.file_status.upper() if body.file_status else None,
            body.playout_status.upper() if body.playout_status else None,
            body.actual_aired_at,
            body.aired_frames,
            body.last_error,
        )
        if not row:
            raise HTTPException(status_code=404, detail="Playlist item not found")
        item = _row_to_dict(row)
        if body.playout_status and body.playout_status.upper() in ("ON_AIR", "DONE", "ERROR"):
            await write_audit(
                conn,
                severity="ERROR" if body.playout_status.upper() == "ERROR" else "INFO",
                category="ENGINE",
                action=f"PLAYOUT_{body.playout_status.upper()}",
                actor_user=auth.actor_user,
                actor_device=auth.actor_device,
                actor_ip=auth.actor_ip,
                ref_playlist_id=row["playlist_id"],
                message=f"Item #{row['order_no']} ({row['lpl_file_id']}) -> {body.playout_status.upper()}",
                details={
                    "title": row["title"],
                    "aired_frames": row["aired_frames"],
                    "last_error": row["last_error"],
                },
            )
    await ws_hub.broadcast("playlist.item_updated", item)
    return {"item": item}


# ---------------------------------------------------------------------------
# Crash-Safe Transfer Queue Endpoints
# ---------------------------------------------------------------------------
def _normalize_target_filename(lpl_file_id: str, target_file_name: Optional[str]) -> str:
    if target_file_name and target_file_name.strip():
        return target_file_name.strip()
    base = lpl_file_id.strip()
    if "." not in base:
        return f"{base}.mxf"
    return base


@app.post("/api/v1/transfers/enqueue", tags=["Transfers"])
async def enqueue_transfers(
    body: TransferEnqueueIn,
    auth: AuthContext = require_roles("admin", "controller", "transfer"),
):
    pool = _get_pool()
    created_jobs: list[dict[str, Any]] = []
    skipped_files: list[dict[str, Any]] = []
    newly_created_count = 0

    async with pool.acquire() as conn:
        async with conn.transaction():
            # Resolve target ENGINE devices (supports Master 206 today + Backup 207 tomorrow!)
            if body.target_device_ids:
                targets = await conn.fetch(
                    """
                    SELECT device_id, target_clips_unc, role
                    FROM devices
                    WHERE device_id = ANY($1::text[]) AND active = TRUE
                    """,
                    body.target_device_ids,
                )
            else:
                targets = await conn.fetch(
                    """
                    SELECT device_id, target_clips_unc, role
                    FROM devices
                    WHERE device_type = 'ENGINE'
                      AND channel_code = $1
                      AND active = TRUE
                    ORDER BY CASE role WHEN 'MASTER' THEN 1 ELSE 2 END, device_id
                    """,
                    body.channel_code,
                )
            if not targets:
                raise HTTPException(
                    status_code=400,
                    detail=f"No active target ENGINE devices found for channel '{body.channel_code}'",
                )

            for dev in targets:
                target_id = dev["device_id"]
                base_unc = (dev["target_clips_unc"] or "").rstrip("\\/")

                for f in body.files:
                    target_name = _normalize_target_filename(f.lpl_file_id, f.target_file_name)
                    dest_path = f.dest_path.strip() or (
                        f"{base_unc}\\{target_name}" if base_unc else target_name
                    )

                    # Deduplicate active job for the same target device + filename
                    existing_active = await conn.fetchrow(
                        """
                        SELECT * FROM transfer_jobs
                        WHERE target_device_id = $1
                          AND LOWER(target_file_name) = LOWER($2)
                          AND status = ANY($3::text[])
                        ORDER BY id DESC
                        LIMIT 1
                        FOR UPDATE
                        """,
                        target_id,
                        target_name,
                        list(ACTIVE_TRANSFER_STATUSES),
                    )
                    if existing_active:
                        # Bump priority if newly requested air time is earlier
                        new_prio = min(existing_active["priority_air_time"], f.priority_air_time)
                        updated = await conn.fetchrow(
                            """
                            UPDATE transfer_jobs
                            SET priority_air_time = $2,
                                playlist_id = COALESCE($3, playlist_id),
                                updated_at = NOW()
                            WHERE id = $1
                            RETURNING *
                            """,
                            existing_active["id"],
                            new_prio,
                            body.playlist_id,
                        )
                        skipped_files.append(
                            {
                                "target_device_id": target_id,
                                "target_file_name": target_name,
                                "reason": f"already_{existing_active['status'].lower()}",
                                "job_id": existing_active["id"],
                            }
                        )
                        if updated:
                            created_jobs.append(_row_to_dict(updated))  # return tracked job
                        continue

                    if not f.force:
                        already_done = await conn.fetchrow(
                            """
                            SELECT id FROM transfer_jobs
                            WHERE target_device_id = $1
                              AND LOWER(target_file_name) = LOWER($2)
                              AND broadcast_date = $3
                              AND status IN ('COMPLETED', 'ALREADY_EXISTS')
                            ORDER BY id DESC
                            LIMIT 1
                            """,
                            target_id,
                            target_name,
                            body.broadcast_date,
                        )
                        if already_done:
                            skipped_files.append(
                                {
                                    "target_device_id": target_id,
                                    "target_file_name": target_name,
                                    "reason": "already_completed_today",
                                    "job_id": already_done["id"],
                                }
                            )
                            continue

                    inserted = await conn.fetchrow(
                        """
                        INSERT INTO transfer_jobs (
                            playlist_id, broadcast_date, channel_code, target_device_id,
                            mam_file_id, lpl_file_id, target_file_name,
                            source_path_hint, dest_path, priority_air_time,
                            status, expected_size_bytes, total_bytes, max_attempts,
                            requested_by_user, requested_by_device, requested_by_ip
                        )
                        VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,'QUEUED',$11,$11,$12,$13,$14,$15)
                        RETURNING *
                        """,
                        body.playlist_id,
                        body.broadcast_date,
                        body.channel_code,
                        target_id,
                        f.mam_file_id,
                        f.lpl_file_id,
                        target_name,
                        f.source_path_hint,
                        dest_path,
                        f.priority_air_time,
                        f.expected_size_bytes,
                        DEFAULT_MAX_ATTEMPTS,
                        auth.actor_user,
                        auth.actor_device,
                        auth.actor_ip,
                    )
                    job_dict = _row_to_dict(inserted)
                    created_jobs.append(job_dict)
                    newly_created_count += 1

                    if body.playlist_id and dev["role"] == "MASTER":
                        await conn.execute(
                            """
                            UPDATE playlist_items
                            SET file_status = 'MISSING', updated_at = NOW()
                            WHERE playlist_id = $1
                              AND lpl_file_id = $2
                              AND file_status = 'UNKNOWN'
                            """,
                            body.playlist_id,
                            f.lpl_file_id,
                        )

            await write_audit(
                conn,
                severity="INFO",
                category="TRANSFER",
                action="TRANSFER_ENQUEUED",
                actor_user=auth.actor_user,
                actor_device=auth.actor_device,
                actor_ip=auth.actor_ip,
                service_node=auth.service_node,
                target_device=",".join(d["device_id"] for d in targets),
                ref_playlist_id=body.playlist_id,
                message=(
                    f"Enqueued {newly_created_count} new transfer job(s) "
                    f"({len(skipped_files)} deduplicated/skipped) for {body.broadcast_date} {body.channel_code}"
                ),
                details={
                    "requested_files": len(body.files),
                    "targets": [d["device_id"] for d in targets],
                },
            )

    for j in created_jobs:
        await ws_hub.broadcast("transfer.updated", j)

    return {
        "jobs": created_jobs,
        "skipped": skipped_files,
    }


@app.post("/api/v1/transfers/claim", tags=["Transfers"])
async def claim_transfers(
    body: TransferClaimIn,
    auth: AuthContext = require_roles("admin", "transfer"),
):
    """Atomically claim next highest-priority QUEUED job(s) using FOR UPDATE SKIP LOCKED."""
    pool = _get_pool()
    claimed: list[dict[str, Any]] = []

    async with pool.acquire() as conn:
        async with conn.transaction():
            candidates = await conn.fetch(
                """
                SELECT id FROM transfer_jobs
                WHERE status = 'QUEUED'
                  AND ($1::text IS NULL OR target_device_id = $1)
                ORDER BY priority_air_time ASC, id ASC
                FOR UPDATE SKIP LOCKED
                LIMIT $2
                """,
                body.target_device_id,
                body.max_jobs,
            )
            if not candidates:
                return {"jobs": []}

            ids = [r["id"] for r in candidates]
            rows = await conn.fetch(
                """
                UPDATE transfer_jobs t
                SET status = 'CLAIMED',
                    worker_node = $2,
                    attempt_count = t.attempt_count + 1,
                    lease_expires_at = NOW() + ($3 || ' seconds')::interval,
                    started_at = COALESCE(t.started_at, NOW()),
                    updated_at = NOW()
                FROM devices d
                WHERE t.id = ANY($1::bigint[])
                  AND d.device_id = t.target_device_id
                RETURNING t.*,
                          d.ip_address AS target_ip,
                          d.control_port AS target_control_port,
                          d.target_clips_unc AS target_clips_unc,
                          d.role AS target_role
                """,
                ids,
                body.worker_node,
                str(body.lease_seconds),
            )
            for r in rows:
                d = _row_to_dict(r)
                claimed.append(d)
                if r["playlist_id"] and r["target_role"] == "MASTER":
                    await conn.execute(
                        """
                        UPDATE playlist_items
                        SET file_status = 'TRANSFERRING', updated_at = NOW()
                        WHERE playlist_id = $1 AND lpl_file_id = $2
                        """,
                        r["playlist_id"],
                        r["lpl_file_id"],
                    )
                await write_audit(
                    conn,
                    severity="INFO",
                    category="TRANSFER",
                    action="TRANSFER_CLAIMED",
                    actor_user=auth.actor_user,
                    actor_device=auth.actor_device or body.worker_node,
                    actor_ip=auth.actor_ip,
                    service_node=body.worker_node,
                    target_device=r["target_device_id"],
                    ref_playlist_id=r["playlist_id"],
                    ref_job_id=r["id"],
                    message=(
                        f"Worker '{body.worker_node}' claimed job #{r['id']} "
                        f"({r['target_file_name']} -> {r['target_device_id']}, attempt {r['attempt_count']})"
                    ),
                    details={"priority_air_time": r["priority_air_time"]},
                    broadcast=False,
                )

    for j in claimed:
        await ws_hub.broadcast("transfer.updated", j)
    return {"jobs": claimed}


@app.post("/api/v1/transfers/{job_id}/progress", tags=["Transfers"])
async def update_transfer_progress(
    job_id: int,
    body: TransferProgressIn,
    _auth: AuthContext = require_roles("admin", "transfer"),
):
    pool = _get_pool()
    pct = 0.0
    if body.total_bytes > 0:
        pct = round(min(100.0, (body.bytes_copied * 100.0) / body.total_bytes), 2)

    async with pool.acquire() as conn:
        row = await conn.fetchrow(
            """
            UPDATE transfer_jobs
            SET status = $2,
                worker_node = $3,
                resolved_source_path = COALESCE(NULLIF($4::text, ''), resolved_source_path),
                dest_path = COALESCE(NULLIF($5::text, ''), dest_path),
                bytes_copied = $6::bigint,
                total_bytes = CASE WHEN $7::bigint > 0 THEN $7::bigint ELSE total_bytes END,
                progress_pct = $8,
                speed_mbps = $9,
                lease_expires_at = NOW() + ($10::text || ' seconds')::interval,
                updated_at = NOW()
            WHERE id = $1
              AND status IN ('CLAIMED', 'COPYING', 'VERIFYING')
            RETURNING *
            """,
            job_id,
            body.status,
            body.worker_node,
            body.resolved_source_path,
            body.dest_path,
            body.bytes_copied,
            body.total_bytes,
            pct,
            body.speed_mbps,
            str(body.lease_seconds),
        )
        if not row:
            raise HTTPException(
                status_code=409,
                detail=f"Job #{job_id} is not active or lease was lost",
            )
        job = _row_to_dict(row)
    await ws_hub.broadcast("transfer.updated", job)
    return {"job": job}


@app.post("/api/v1/transfers/{job_id}/complete", tags=["Transfers"])
async def complete_transfer(
    job_id: int,
    body: TransferCompleteIn,
    auth: AuthContext = require_roles("admin", "transfer"),
):
    pool = _get_pool()
    async with pool.acquire() as conn:
        async with conn.transaction():
            row = await conn.fetchrow(
                """
                UPDATE transfer_jobs
                SET status = $2,
                    worker_node = $3,
                    resolved_source_path = CASE WHEN $4::text <> '' THEN $4::text ELSE resolved_source_path END,
                    dest_path = CASE WHEN $5::text <> '' THEN $5::text ELSE dest_path END,
                    total_bytes = CASE WHEN $6::bigint > 0 THEN $6::bigint ELSE total_bytes END,
                    bytes_copied = CASE WHEN $6::bigint > 0 THEN $6::bigint ELSE total_bytes END,
                    progress_pct = 100.0,
                    speed_mbps = 0.0,
                    source_sample_sha256 = $7,
                    dest_sample_sha256 = $8,
                    engine_probe_ok = $9,
                    lease_expires_at = NULL,
                    last_error = '',
                    completed_at = NOW(),
                    updated_at = NOW()
                WHERE id = $1
                RETURNING *
                """,
                job_id,
                body.status,
                body.worker_node,
                body.resolved_source_path,
                body.dest_path,
                body.total_bytes,
                body.source_sample_sha256,
                body.dest_sample_sha256,
                body.engine_probe_ok,
            )
            if not row:
                raise HTTPException(status_code=404, detail="Transfer job not found")

            target_role = await conn.fetchval(
                "SELECT role FROM devices WHERE device_id = $1",
                row["target_device_id"],
            )
            if target_role == "MASTER":
                # Update current playlist items for this date/channel + lpl_file_id to READY
                await conn.execute(
                    """
                    UPDATE playlist_items pi
                    SET file_status = 'READY',
                        last_error = '',
                        updated_at = NOW()
                    FROM daily_playlists dp
                    WHERE pi.playlist_id = dp.id
                      AND dp.broadcast_date = $1
                      AND dp.channel_code = $2
                      AND dp.is_current = TRUE
                      AND pi.lpl_file_id = $3
                    """,
                    row["broadcast_date"],
                    row["channel_code"],
                    row["lpl_file_id"],
                )

            await write_audit(
                conn,
                severity="INFO",
                category="TRANSFER",
                action=f"TRANSFER_{body.status}",
                actor_user=auth.actor_user,
                actor_device=auth.actor_device or body.worker_node,
                actor_ip=auth.actor_ip,
                service_node=body.worker_node,
                target_device=row["target_device_id"],
                ref_playlist_id=row["playlist_id"],
                ref_job_id=job_id,
                message=(
                    f"Job #{job_id} ({row['target_file_name']} -> {row['target_device_id']}) "
                    f"{body.status} (probe_ok={body.engine_probe_ok})"
                ),
                details={
                    "resolved_source_path": row["resolved_source_path"],
                    "dest_path": row["dest_path"],
                    "total_bytes": row["total_bytes"],
                    "note": body.note,
                },
            )
            job = _row_to_dict(row)
    await ws_hub.broadcast("transfer.updated", job)
    return {"job": job}


@app.post("/api/v1/transfers/{job_id}/fail", tags=["Transfers"])
async def fail_transfer(
    job_id: int,
    body: TransferFailIn,
    auth: AuthContext = require_roles("admin", "transfer"),
):
    pool = _get_pool()
    async with pool.acquire() as conn:
        async with conn.transaction():
            existing = await conn.fetchrow(
                "SELECT * FROM transfer_jobs WHERE id = $1 FOR UPDATE", job_id
            )
            if not existing:
                raise HTTPException(status_code=404, detail="Transfer job not found")

            attempts = existing["attempt_count"]
            max_attempts = existing["max_attempts"]

            if body.deferred_on_air:
                new_status = "DEFERRED_ON_AIR"
                retry_sec = body.retry_after_seconds or 60
                # Don't burn retry budget while file is actively ON-AIR
                adj_attempts = max(0, attempts - 1)
                severity = "WARN"
                action = "TRANSFER_DEFERRED_ON_AIR"
            elif body.permanent or attempts >= max_attempts:
                new_status = "DEAD_LETTER"
                retry_sec = None
                adj_attempts = attempts
                severity = "ERROR"
                action = "TRANSFER_DEAD_LETTER"
            else:
                new_status = "FAILED_RETRY"
                retry_sec = body.retry_after_seconds or min(
                    120, 15 * (2 ** max(0, attempts - 1))
                )
                adj_attempts = attempts
                severity = "WARN"
                action = "TRANSFER_FAILED_RETRY"

            next_retry_at = (
                datetime.now(timezone.utc) + timedelta(seconds=retry_sec)
                if retry_sec is not None
                else None
            )

            row = await conn.fetchrow(
                """
                UPDATE transfer_jobs
                SET status = $2,
                    attempt_count = $3,
                    next_retry_at = $4,
                    worker_node = '',
                    lease_expires_at = NULL,
                    speed_mbps = 0.0,
                    last_error = $5,
                    updated_at = NOW()
                WHERE id = $1
                RETURNING *
                """,
                job_id,
                new_status,
                adj_attempts,
                next_retry_at,
                body.error_message[:2000],
            )

            if new_status == "DEAD_LETTER":
                target_role = await conn.fetchval(
                    "SELECT role FROM devices WHERE device_id = $1",
                    row["target_device_id"],
                )
                if target_role == "MASTER":
                    await conn.execute(
                        """
                        UPDATE playlist_items pi
                        SET file_status = 'ERROR',
                            last_error = $4,
                            updated_at = NOW()
                        FROM daily_playlists dp
                        WHERE pi.playlist_id = dp.id
                          AND dp.broadcast_date = $1
                          AND dp.channel_code = $2
                          AND dp.is_current = TRUE
                          AND pi.lpl_file_id = $3
                          AND pi.file_status <> 'READY'
                        """,
                        row["broadcast_date"],
                        row["channel_code"],
                        row["lpl_file_id"],
                        body.error_message[:500],
                    )

            await write_audit(
                conn,
                severity=severity,
                category="TRANSFER",
                action=action,
                actor_user=auth.actor_user,
                actor_device=auth.actor_device or body.worker_node,
                actor_ip=auth.actor_ip,
                service_node=body.worker_node,
                target_device=row["target_device_id"],
                ref_playlist_id=row["playlist_id"],
                ref_job_id=job_id,
                message=(
                    f"Job #{job_id} ({row['target_file_name']}) -> {new_status}: "
                    f"{body.error_message[:300]}"
                ),
                details={
                    "attempt_count": adj_attempts,
                    "max_attempts": max_attempts,
                    "retry_after_seconds": retry_sec,
                    "permanent": body.permanent,
                },
            )
            job = _row_to_dict(row)
    await ws_hub.broadcast("transfer.updated", job)
    return {"job": job}


@app.post("/api/v1/transfers/{job_id}/retry", tags=["Transfers"])
async def retry_transfer(
    job_id: int,
    auth: AuthContext = require_roles("admin", "controller"),
):
    pool = _get_pool()
    async with pool.acquire() as conn:
        row = await conn.fetchrow(
            """
            UPDATE transfer_jobs
            SET status = 'QUEUED',
                attempt_count = 0,
                next_retry_at = NULL,
                worker_node = '',
                lease_expires_at = NULL,
                bytes_copied = 0,
                progress_pct = 0.0,
                speed_mbps = 0.0,
                last_error = '',
                updated_at = NOW()
            WHERE id = $1
              AND status IN ('DEAD_LETTER', 'FAILED_RETRY', 'DEFERRED_ON_AIR', 'CANCELLED')
            RETURNING *
            """,
            job_id,
        )
        if not row:
            raise HTTPException(
                status_code=409,
                detail="Transfer job not found or cannot be retried in its current state",
            )
        await write_audit(
            conn,
            severity="INFO",
            category="TRANSFER",
            action="TRANSFER_MANUAL_RETRY",
            actor_user=auth.actor_user,
            actor_device=auth.actor_device,
            actor_ip=auth.actor_ip,
            target_device=row["target_device_id"],
            ref_playlist_id=row["playlist_id"],
            ref_job_id=job_id,
            message=f"Manual retry triggered for job #{job_id} ({row['target_file_name']})",
        )
        job = _row_to_dict(row)
    await ws_hub.broadcast("transfer.updated", job)
    return {"job": job}


@app.post("/api/v1/transfers/{job_id}/cancel", tags=["Transfers"])
async def cancel_transfer(
    job_id: int,
    auth: AuthContext = require_roles("admin", "controller"),
):
    pool = _get_pool()
    async with pool.acquire() as conn:
        row = await conn.fetchrow(
            """
            UPDATE transfer_jobs
            SET status = 'CANCELLED',
                worker_node = '',
                lease_expires_at = NULL,
                next_retry_at = NULL,
                speed_mbps = 0.0,
                updated_at = NOW()
            WHERE id = $1
              AND status NOT IN ('COMPLETED', 'ALREADY_EXISTS', 'CANCELLED')
            RETURNING *
            """,
            job_id,
        )
        if not row:
            raise HTTPException(
                status_code=409,
                detail="Transfer job not found or already completed/cancelled",
            )
        await write_audit(
            conn,
            severity="WARN",
            category="TRANSFER",
            action="TRANSFER_CANCELLED",
            actor_user=auth.actor_user,
            actor_device=auth.actor_device,
            actor_ip=auth.actor_ip,
            target_device=row["target_device_id"],
            ref_playlist_id=row["playlist_id"],
            ref_job_id=job_id,
            message=f"Cancelled job #{job_id} ({row['target_file_name']})",
        )
        job = _row_to_dict(row)
    await ws_hub.broadcast("transfer.updated", job)
    return {"job": job}


@app.post("/api/v1/transfers/clear", tags=["Transfers"])
async def clear_finished_transfers(
    channel_code: Optional[str] = Query(default=None),
    include_errors: bool = Query(default=True),
    auth: AuthContext = require_roles("admin", "controller"),
):
    """Remove completed/cancelled (and optionally dead-letter/failed) transfer records without touching active jobs."""
    statuses = ["COMPLETED", "ALREADY_EXISTS", "CANCELLED"]
    if include_errors:
        statuses.extend(["DEAD_LETTER", "FAILED_RETRY"])

    pool = _get_pool()
    async with pool.acquire() as conn:
        if channel_code:
            deleted = await conn.fetchval(
                """
                WITH del AS (
                    DELETE FROM transfer_jobs
                    WHERE channel_code = $1
                      AND status = ANY($2::text[])
                    RETURNING id
                )
                SELECT COUNT(*) FROM del
                """,
                channel_code,
                statuses,
            )
        else:
            deleted = await conn.fetchval(
                """
                WITH del AS (
                    DELETE FROM transfer_jobs
                    WHERE status = ANY($1::text[])
                    RETURNING id
                )
                SELECT COUNT(*) FROM del
                """,
                statuses,
            )
        await write_audit(
            conn,
            severity="INFO",
            category="TRANSFER",
            action="TRANSFERS_CLEARED",
            actor_user=auth.actor_user,
            actor_device=auth.actor_device,
            actor_ip=auth.actor_ip,
            message=f"Cleared {deleted or 0} finished transfer job(s) (channel={channel_code or 'ALL'})",
        )
    await ws_hub.broadcast("transfer.cleared", {"channel_code": channel_code or "ALL", "deleted": int(deleted or 0)})
    return {"deleted": int(deleted or 0), "channel_code": channel_code or "ALL"}


@app.get("/api/v1/transfers", tags=["Transfers"])
async def list_transfers(
    broadcast_date: Optional[date] = Query(default=None),
    channel_code: Optional[str] = Query(default=None),
    target_device_id: Optional[str] = Query(default=None),
    status_filter: Optional[str] = Query(default=None, alias="status"),
    limit: int = Query(default=200, ge=1, le=1000),
    _auth: AuthContext = require_roles("admin", "controller", "transfer", "web"),
):
    pool = _get_pool()
    conditions: list[str] = []
    params: list[Any] = []
    if broadcast_date:
        params.append(broadcast_date)
        conditions.append(f"broadcast_date = ${len(params)}")
    if channel_code:
        params.append(channel_code)
        conditions.append(f"channel_code = ${len(params)}")
    if target_device_id:
        params.append(target_device_id)
        conditions.append(f"target_device_id = ${len(params)}")
    if status_filter:
        statuses = [s.strip().upper() for s in status_filter.split(",") if s.strip()]
        params.append(statuses)
        conditions.append(f"status = ANY(${len(params)}::text[])")
    params.append(limit)
    where_sql = f"WHERE {' AND '.join(conditions)}" if conditions else ""

    async with pool.acquire() as conn:
        rows = await conn.fetch(
            f"""
            SELECT * FROM transfer_jobs
            {where_sql}
            ORDER BY broadcast_date DESC, priority_air_time ASC, id DESC
            LIMIT ${len(params)}
            """,
            *params,
        )
    return {"jobs": _rows_to_list(rows)}


# ---------------------------------------------------------------------------
# Audit Log Endpoints
# ---------------------------------------------------------------------------
@app.get("/api/v1/audit", tags=["Audit"])
async def list_audit_logs(
    severity: Optional[str] = Query(default=None),
    category: Optional[str] = Query(default=None),
    device: Optional[str] = Query(default=None),
    limit: int = Query(default=100, ge=1, le=500),
    _auth: AuthContext = require_roles("admin", "controller", "transfer", "web"),
):
    pool = _get_pool()
    conditions: list[str] = []
    params: list[Any] = []
    if severity:
        sevs = [s.strip().upper() for s in severity.split(",") if s.strip()]
        params.append(sevs)
        conditions.append(f"severity = ANY(${len(params)}::text[])")
    if category:
        params.append(category.upper())
        conditions.append(f"category = ${len(params)}")
    if device:
        params.append(device)
        conditions.append(
            f"(target_device = ${len(params)} OR actor_device = ${len(params)} OR service_node = ${len(params)})"
        )
    params.append(limit)
    where_sql = f"WHERE {' AND '.join(conditions)}" if conditions else ""

    async with pool.acquire() as conn:
        rows = await conn.fetch(
            f"SELECT * FROM audit_logs {where_sql} ORDER BY created_at DESC LIMIT ${len(params)}",
            *params,
        )
    return {"logs": _rows_to_list(rows)}


@app.post("/api/v1/audit", tags=["Audit"])
async def create_audit_log(
    body: AuditCreateIn,
    auth: AuthContext = require_roles("admin", "controller", "transfer"),
):
    pool = _get_pool()
    async with pool.acquire() as conn:
        entry = await write_audit(
            conn,
            severity=body.severity,
            category=body.category,
            action=body.action,
            actor_user=auth.actor_user,
            actor_device=auth.actor_device,
            actor_ip=auth.actor_ip,
            service_node=auth.service_node,
            target_device=body.target_device,
            ref_playlist_id=body.ref_playlist_id,
            ref_job_id=body.ref_job_id,
            message=body.message,
            details=body.details,
        )
    return {"log": entry}


# ---------------------------------------------------------------------------
# Live WebSocket Stream (Controller + Web Portal)
# ---------------------------------------------------------------------------
@app.websocket("/api/v1/ws/live")
async def websocket_live(
    websocket: WebSocket,
    api_key: Optional[str] = Query(default=None),
):
    key = api_key or websocket.headers.get("x-api-key")
    role = _resolve_role(key)
    if role is None:
        await websocket.close(code=4401, reason="Unauthorized")
        return

    await ws_hub.connect(websocket)
    try:
        await websocket.send_text(
            json.dumps(
                {
                    "type": "connected",
                    "role": role,
                    "ts": datetime.now(timezone.utc).isoformat(),
                }
            )
        )
        while True:
            # Keepalive ping/pong from clients
            msg = await websocket.receive_text()
            if msg.strip().lower() == "ping":
                await websocket.send_text(
                    json.dumps(
                        {"type": "pong", "ts": datetime.now(timezone.utc).isoformat()}
                    )
                )
    except WebSocketDisconnect:
        pass
    except Exception:
        pass
    finally:
        await ws_hub.disconnect(websocket)


# Register V2 detailed broadcast logging, proof-of-play reports & user management endpoints
register_v2_routes(app, _get_pool, require_roles, ws_hub, _row_to_dict)
