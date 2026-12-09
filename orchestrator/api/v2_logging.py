"""
Broadcast Playout Orchestrator v2.0 — Detailed Broadcast Logging, Proof-of-Play & Web Portal Reporting.

Tables managed (idempotent CREATE TABLE IF NOT EXISTS on startup):
  - users
  - as_run_events       (clips, commercials/reklam, promos, live SDI, slate + silence/drop/jitter/skip)
  - overlay_events      (BANNER, LOGO, CLOCK, IMSAKIYE, SUBTITLE + during_clip context)
  - technical_events    (FRAME_DROP, AUDIO_SILENCE, SYNC_JITTER, GENLOCK_UNLOCK, SDI_INPUT_LOST, etc.)
  - system_events       (CONTROLLER, TRANSFER_SERVICE, ENGINE, SMB, MAM_DB health & operator events)
"""

from __future__ import annotations

import hashlib
import logging
import secrets
from datetime import date, datetime, timezone
from typing import Any, Callable, Optional

import asyncpg
from fastapi import FastAPI, HTTPException, Query
from pydantic import BaseModel, Field

logger = logging.getLogger("orchestrator.v2")

V2_SCHEMA_SQL = """
CREATE TABLE IF NOT EXISTS users (
    id              BIGSERIAL PRIMARY KEY,
    username        TEXT UNIQUE NOT NULL,
    full_name       TEXT NOT NULL DEFAULT '',
    email           TEXT NOT NULL DEFAULT '',
    role            TEXT NOT NULL DEFAULT 'VIEWER',
    password_hash   TEXT NOT NULL DEFAULT '',
    active          BOOLEAN NOT NULL DEFAULT TRUE,
    last_login_at   TIMESTAMPTZ,
    last_login_ip   TEXT NOT NULL DEFAULT '',
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS as_run_events (
    id                    BIGSERIAL PRIMARY KEY,
    broadcast_date        DATE NOT NULL,
    channel_code          TEXT NOT NULL DEFAULT 'Semerkand_HD',
    device_id             TEXT NOT NULL DEFAULT 'playout-206-master',
    playlist_item_id      TEXT NOT NULL DEFAULT '',
    mam_file_id           INTEGER,
    lpl_file_id           TEXT NOT NULL DEFAULT '',
    file_name             TEXT NOT NULL DEFAULT '',
    title                 TEXT NOT NULL,
    category              TEXT NOT NULL DEFAULT '',
    item_type             TEXT NOT NULL DEFAULT 'CLIP',
    is_commercial         BOOLEAN NOT NULL DEFAULT FALSE,
    logo_file             TEXT NOT NULL DEFAULT '',
    started_at            TIMESTAMPTZ NOT NULL,
    ended_at              TIMESTAMPTZ NOT NULL,
    planned_duration_sec  DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    actual_duration_sec   DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    in_frame              BIGINT NOT NULL DEFAULT 0,
    out_frame             BIGINT NOT NULL DEFAULT -1,
    completion_status     TEXT NOT NULL DEFAULT 'COMPLETED',
    dropped_frames        INTEGER NOT NULL DEFAULT 0,
    audio_silence_sec     DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    audio_silence_count   INTEGER NOT NULL DEFAULT 0,
    max_jitter_ms         DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    av_sync_drift_ms      DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    error_details         TEXT NOT NULL DEFAULT '',
    meta_json             JSONB NOT NULL DEFAULT '{}'::jsonb,
    created_at            TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_as_run_date_chan
    ON as_run_events (broadcast_date DESC, channel_code, started_at DESC);
CREATE INDEX IF NOT EXISTS idx_as_run_commercial
    ON as_run_events (broadcast_date DESC, channel_code, is_commercial);

CREATE TABLE IF NOT EXISTS overlay_events (
    id                    BIGSERIAL PRIMARY KEY,
    broadcast_date        DATE NOT NULL,
    channel_code          TEXT NOT NULL DEFAULT 'Semerkand_HD',
    device_id             TEXT NOT NULL DEFAULT 'playout-206-master',
    overlay_type          TEXT NOT NULL,
    asset_name            TEXT NOT NULL DEFAULT '',
    started_at            TIMESTAMPTZ NOT NULL,
    ended_at              TIMESTAMPTZ NOT NULL,
    duration_sec          DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    during_clip_title     TEXT NOT NULL DEFAULT '',
    during_clip_file_id   TEXT NOT NULL DEFAULT '',
    during_clip_tc        TEXT NOT NULL DEFAULT '',
    triggered_by          TEXT NOT NULL DEFAULT 'OPERATOR',
    status                TEXT NOT NULL DEFAULT 'OK',
    error_message         TEXT NOT NULL DEFAULT '',
    meta_json             JSONB NOT NULL DEFAULT '{}'::jsonb,
    created_at            TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_overlay_date_type
    ON overlay_events (broadcast_date DESC, channel_code, overlay_type, started_at DESC);

CREATE TABLE IF NOT EXISTS technical_events (
    id                    BIGSERIAL PRIMARY KEY,
    created_at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    broadcast_date        DATE NOT NULL,
    channel_code          TEXT NOT NULL DEFAULT 'Semerkand_HD',
    device_id             TEXT NOT NULL DEFAULT 'playout-206-master',
    event_type            TEXT NOT NULL,
    severity              TEXT NOT NULL DEFAULT 'WARN',
    during_clip_title     TEXT NOT NULL DEFAULT '',
    during_clip_file_id   TEXT NOT NULL DEFAULT '',
    duration_sec          DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    metric_value          DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    message               TEXT NOT NULL,
    details_json          JSONB NOT NULL DEFAULT '{}'::jsonb
);
CREATE INDEX IF NOT EXISTS idx_technical_date_type
    ON technical_events (broadcast_date DESC, channel_code, event_type, created_at DESC);

CREATE TABLE IF NOT EXISTS system_events (
    id                    BIGSERIAL PRIMARY KEY,
    created_at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    broadcast_date        DATE NOT NULL,
    device_id             TEXT NOT NULL DEFAULT '',
    component             TEXT NOT NULL DEFAULT 'SYSTEM',
    severity              TEXT NOT NULL DEFAULT 'INFO',
    event_type            TEXT NOT NULL DEFAULT 'STATUS',
    actor_user            TEXT NOT NULL DEFAULT '',
    message               TEXT NOT NULL,
    details_json          JSONB NOT NULL DEFAULT '{}'::jsonb
);
CREATE INDEX IF NOT EXISTS idx_system_events_date
    ON system_events (broadcast_date DESC, component, created_at DESC);

CREATE TABLE IF NOT EXISTS playlist_rollover_boundaries (
    id              BIGSERIAL PRIMARY KEY,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    channel_code    TEXT NOT NULL DEFAULT 'Semerkand_HD',
    broadcast_date  TEXT NOT NULL DEFAULT '',
    list_label      TEXT NOT NULL DEFAULT '',
    first_item_id   TEXT NOT NULL,
    item_count      INTEGER NOT NULL DEFAULT 0,
    status          TEXT NOT NULL DEFAULT 'PENDING', -- 'PENDING' | 'COMPLETED' | 'EXPIRED'
    purged_count    INTEGER NOT NULL DEFAULT 0,
    completed_at    TIMESTAMPTZ
);
CREATE INDEX IF NOT EXISTS idx_rollover_pending
    ON playlist_rollover_boundaries (channel_code, status, id);
"""


def _hash_password(raw: str) -> str:
    salt = secrets.token_hex(16)
    dk = hashlib.pbkdf2_hmac("sha256", raw.encode("utf-8"), salt.encode("utf-8"), 120_000)
    return f"pbkdf2_sha256${salt}${dk.hex()}"


async def ensure_v2_schema(pool: asyncpg.Pool) -> None:
    async with pool.acquire() as conn:
        await conn.execute(V2_SCHEMA_SQL)
        # Seed default admin user if users table is empty (does not overwrite existing users)
        cnt = await conn.fetchval("SELECT COUNT(*) FROM users")
        if cnt == 0:
            await conn.execute(
                """
                INSERT INTO users (username, full_name, role, password_hash, active)
                VALUES ('admin', 'Sistem Yöneticisi', 'ADMIN', $1, TRUE)
                ON CONFLICT (username) DO NOTHING
                """,
                _hash_password("Semerkand2026!"),
            )
    logger.info("V2 broadcast logging schema verified (users, as_run_events, overlay_events, technical_events, system_events).")


# ---------------------------------------------------------------------------
# Pydantic Models
# ---------------------------------------------------------------------------
class AsRunEventIn(BaseModel):
    broadcast_date: Optional[date] = None
    channel_code: str = Field(default="Semerkand_HD", max_length=64)
    device_id: str = Field(default="playout-206-master", max_length=64)
    playlist_item_id: str = ""
    mam_file_id: Optional[int] = None
    lpl_file_id: str = ""
    file_name: str = ""
    title: str = Field(..., min_length=1, max_length=512)
    category: str = ""
    item_type: str = Field(default="CLIP", pattern="^(CLIP|LIVE|SLATE)$")
    is_commercial: bool = False
    logo_file: str = ""
    started_at: datetime
    ended_at: datetime
    planned_duration_sec: float = 0.0
    actual_duration_sec: float = 0.0
    in_frame: int = 0
    out_frame: int = -1
    completion_status: str = Field(
        default="COMPLETED",
        pattern="^(COMPLETED|SKIPPED_EARLY|FILE_MISSING|DECODE_ERROR|ABORTED_LIVE|ABORTED_SLATE)$",
    )
    dropped_frames: int = 0
    audio_silence_sec: float = 0.0
    audio_silence_count: int = 0
    max_jitter_ms: float = 0.0
    av_sync_drift_ms: float = 0.0
    error_details: str = ""
    meta_json: dict[str, Any] = Field(default_factory=dict)


class OverlayEventIn(BaseModel):
    broadcast_date: Optional[date] = None
    channel_code: str = Field(default="Semerkand_HD", max_length=64)
    device_id: str = Field(default="playout-206-master", max_length=64)
    overlay_type: str = Field(..., pattern="^(BANNER|LOGO|CLOCK|IMSAKIYE|SUBTITLE)$")
    asset_name: str = ""
    started_at: datetime
    ended_at: datetime
    duration_sec: float = 0.0
    during_clip_title: str = ""
    during_clip_file_id: str = ""
    during_clip_tc: str = ""
    triggered_by: str = Field(default="OPERATOR", pattern="^(AUTO_RULE|OPERATOR|SCHEDULE)$")
    status: str = Field(default="OK", pattern="^(OK|ERROR)$")
    error_message: str = ""
    meta_json: dict[str, Any] = Field(default_factory=dict)


class TechnicalEventIn(BaseModel):
    broadcast_date: Optional[date] = None
    channel_code: str = Field(default="Semerkand_HD", max_length=64)
    device_id: str = Field(default="playout-206-master", max_length=64)
    event_type: str = Field(..., min_length=1, max_length=64)
    severity: str = Field(default="WARN", pattern="^(INFO|WARN|ERROR|CRITICAL)$")
    during_clip_title: str = ""
    during_clip_file_id: str = ""
    duration_sec: float = 0.0
    metric_value: float = 0.0
    message: str = Field(..., min_length=1, max_length=2000)
    details_json: dict[str, Any] = Field(default_factory=dict)


class SystemEventIn(BaseModel):
    broadcast_date: Optional[date] = None
    device_id: str = ""
    component: str = Field(default="SYSTEM", max_length=64)
    severity: str = Field(default="INFO", pattern="^(INFO|WARN|ERROR|CRITICAL)$")
    event_type: str = Field(default="STATUS", max_length=64)
    actor_user: str = ""
    message: str = Field(..., min_length=1, max_length=2000)
    details_json: dict[str, Any] = Field(default_factory=dict)


class UserCreateIn(BaseModel):
    username: str = Field(..., min_length=2, max_length=64)
    full_name: str = ""
    email: str = ""
    role: str = Field(default="MCR_OPERATOR", pattern="^(ADMIN|MCR_OPERATOR|VIEWER)$")
    password: str = Field(default="", max_length=128)
    active: bool = True


class UserPatchIn(BaseModel):
    full_name: Optional[str] = None
    email: Optional[str] = None
    role: Optional[str] = Field(default=None, pattern="^(ADMIN|MCR_OPERATOR|VIEWER)$")
    password: Optional[str] = Field(default=None, max_length=128)
    active: Optional[bool] = None


class RolloverBoundaryIn(BaseModel):
    channel_code: str = Field(default="Semerkand_HD", max_length=64)
    broadcast_date: str = Field(default="", max_length=32)
    list_label: str = Field(default="", max_length=256)
    first_item_id: str = Field(..., min_length=1, max_length=128)
    item_count: int = 0


class RolloverCompleteIn(BaseModel):
    status: str = Field(default="COMPLETED", pattern="^(COMPLETED|EXPIRED)$")
    purged_count: int = 0


def _fmt_hhmmss(dt_val: Any) -> str:
    if isinstance(dt_val, datetime):
        return dt_val.astimezone().strftime("%H:%M:%S")
    return str(dt_val or "")


# ---------------------------------------------------------------------------
# Route Registration
# ---------------------------------------------------------------------------
def register_v2_routes(
    app: FastAPI,
    get_pool: Callable[[], asyncpg.Pool],
    require_roles: Callable[..., Any],
    ws_hub: Any,
    row_to_dict: Callable[[asyncpg.Record], dict[str, Any]],
) -> None:

    # ======================== INGESTION ENDPOINTS ========================

    @app.post("/api/v1/as-run", tags=["Broadcast Logs"])
    async def create_as_run_event(
        body: AsRunEventIn,
        _auth: Any = require_roles("admin", "transfer", "controller"),
    ):
        pool = get_pool()
        bdate = body.broadcast_date or body.started_at.date()
        actual_sec = body.actual_duration_sec
        if actual_sec <= 0 and body.ended_at > body.started_at:
            actual_sec = round((body.ended_at - body.started_at).total_seconds(), 2)

        async with pool.acquire() as conn:
            row = await conn.fetchrow(
                """
                INSERT INTO as_run_events (
                    broadcast_date, channel_code, device_id, playlist_item_id,
                    mam_file_id, lpl_file_id, file_name, title, category,
                    item_type, is_commercial, logo_file, started_at, ended_at,
                    planned_duration_sec, actual_duration_sec, in_frame, out_frame,
                    completion_status, dropped_frames, audio_silence_sec,
                    audio_silence_count, max_jitter_ms, av_sync_drift_ms,
                    error_details, meta_json
                )
                VALUES (
                    $1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,
                    $15,$16,$17,$18,$19,$20,$21,$22,$23,$24,$25,$26::jsonb
                )
                RETURNING *
                """,
                bdate, body.channel_code, body.device_id, body.playlist_item_id,
                body.mam_file_id, body.lpl_file_id, body.file_name, body.title,
                body.category, body.item_type, body.is_commercial, body.logo_file,
                body.started_at, body.ended_at, body.planned_duration_sec, actual_sec,
                body.in_frame, body.out_frame, body.completion_status,
                body.dropped_frames, body.audio_silence_sec, body.audio_silence_count,
                body.max_jitter_ms, body.av_sync_drift_ms, body.error_details,
                body.meta_json,
            )
            ev = row_to_dict(row)
        await ws_hub.broadcast("as_run.logged", ev)
        return {"event": ev}

    @app.post("/api/v1/overlays", tags=["Broadcast Logs"])
    async def create_overlay_event(
        body: OverlayEventIn,
        _auth: Any = require_roles("admin", "transfer", "controller"),
    ):
        pool = get_pool()
        bdate = body.broadcast_date or body.started_at.date()
        dur = body.duration_sec
        if dur <= 0 and body.ended_at > body.started_at:
            dur = round((body.ended_at - body.started_at).total_seconds(), 2)

        async with pool.acquire() as conn:
            row = await conn.fetchrow(
                """
                INSERT INTO overlay_events (
                    broadcast_date, channel_code, device_id, overlay_type,
                    asset_name, started_at, ended_at, duration_sec,
                    during_clip_title, during_clip_file_id, during_clip_tc,
                    triggered_by, status, error_message, meta_json
                )
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15::jsonb)
                RETURNING *
                """,
                bdate, body.channel_code, body.device_id, body.overlay_type,
                body.asset_name, body.started_at, body.ended_at, dur,
                body.during_clip_title, body.during_clip_file_id, body.during_clip_tc,
                body.triggered_by, body.status, body.error_message, body.meta_json,
            )
            ev = row_to_dict(row)
        await ws_hub.broadcast("overlay.logged", ev)
        return {"event": ev}

    @app.post("/api/v1/technical-events", tags=["Broadcast Logs"])
    async def create_technical_event(
        body: TechnicalEventIn,
        _auth: Any = require_roles("admin", "transfer", "controller"),
    ):
        pool = get_pool()
        bdate = body.broadcast_date or datetime.now(timezone.utc).date()
        async with pool.acquire() as conn:
            row = await conn.fetchrow(
                """
                INSERT INTO technical_events (
                    broadcast_date, channel_code, device_id, event_type,
                    severity, during_clip_title, during_clip_file_id,
                    duration_sec, metric_value, message, details_json
                )
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11::jsonb)
                RETURNING *
                """,
                bdate, body.channel_code, body.device_id, body.event_type,
                body.severity, body.during_clip_title, body.during_clip_file_id,
                body.duration_sec, body.metric_value, body.message, body.details_json,
            )
            ev = row_to_dict(row)
        await ws_hub.broadcast("technical.logged", ev)
        return {"event": ev}

    @app.post("/api/v1/system-events", tags=["Broadcast Logs"])
    async def create_system_event(
        body: SystemEventIn,
        auth: Any = require_roles("admin", "transfer", "controller"),
    ):
        pool = get_pool()
        bdate = body.broadcast_date or datetime.now(timezone.utc).date()
        actor = body.actor_user or getattr(auth, "actor_user", "")
        device = body.device_id or getattr(auth, "actor_device", "")
        async with pool.acquire() as conn:
            row = await conn.fetchrow(
                """
                INSERT INTO system_events (
                    broadcast_date, device_id, component, severity,
                    event_type, actor_user, message, details_json
                )
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8::jsonb)
                RETURNING *
                """,
                bdate, device, body.component, body.severity,
                body.event_type, actor, body.message, body.details_json,
            )
            ev = row_to_dict(row)
        return {"event": ev}

    # ======================== WEB PORTAL REPORT ENDPOINTS ========================

    @app.get("/api/v1/reports/daily-clips", tags=["Reports"])
    async def report_daily_clips(
        broadcast_date: date = Query(default_factory=lambda: datetime.now(timezone.utc).date()),
        channel_code: str = Query(default="Semerkand_HD"),
        include_commercials: bool = Query(default=True),
        _auth: Any = require_roles("admin", "controller", "transfer", "web"),
    ):
        pool = get_pool()
        async with pool.acquire() as conn:
            cond = "broadcast_date = $1 AND channel_code = $2"
            if not include_commercials:
                cond += " AND is_commercial = FALSE"

            rows = await conn.fetch(
                f"SELECT * FROM as_run_events WHERE {cond} ORDER BY started_at ASC",
                broadcast_date, channel_code,
            )
            summary_rows = await conn.fetch(
                f"""
                SELECT
                    lpl_file_id,
                    MAX(title) AS title,
                    MAX(category) AS category,
                    BOOL_OR(is_commercial) AS is_commercial,
                    COUNT(*) AS play_count,
                    ROUND(SUM(actual_duration_sec)::numeric, 2) AS total_duration_sec,
                    COUNT(*) FILTER (WHERE completion_status = 'COMPLETED') AS completed_count,
                    COUNT(*) FILTER (WHERE completion_status = 'SKIPPED_EARLY') AS skipped_early_count,
                    COUNT(*) FILTER (WHERE completion_status NOT IN ('COMPLETED')) AS anomaly_count,
                    SUM(dropped_frames) AS dropped_frames_total,
                    ROUND(SUM(audio_silence_sec)::numeric, 2) AS silence_sec_total,
                    SUM(audio_silence_count) AS silence_count_total,
                    ROUND(MAX(max_jitter_ms)::numeric, 2) AS max_jitter_ms
                FROM as_run_events
                WHERE {cond}
                GROUP BY lpl_file_id
                ORDER BY play_count DESC, total_duration_sec DESC
                """,
                broadcast_date, channel_code,
            )
        return {
            "broadcast_date": str(broadcast_date),
            "channel_code": channel_code,
            "total_events": len(rows),
            "total_duration_sec": round(sum(float(r["actual_duration_sec"]) for r in rows), 2),
            "summary": [row_to_dict(r) for r in summary_rows],
            "events": [row_to_dict(r) for r in rows],
        }

    @app.get("/api/v1/reports/daily-commercials", tags=["Reports"])
    async def report_daily_commercials(
        broadcast_date: date = Query(default_factory=lambda: datetime.now(timezone.utc).date()),
        channel_code: str = Query(default="Semerkand_HD"),
        _auth: Any = require_roles("admin", "controller", "transfer", "web"),
    ):
        pool = get_pool()
        async with pool.acquire() as conn:
            rows = await conn.fetch(
                """
                SELECT * FROM as_run_events
                WHERE broadcast_date = $1 AND channel_code = $2 AND is_commercial = TRUE
                ORDER BY started_at ASC
                """,
                broadcast_date, channel_code,
            )

        grouped: dict[str, dict[str, Any]] = {}
        for r in rows:
            key = r["lpl_file_id"] or r["title"]
            g = grouped.setdefault(
                key,
                {
                    "lpl_file_id": r["lpl_file_id"],
                    "title": r["title"],
                    "play_count": 0,
                    "total_duration_sec": 0.0,
                    "air_times": [],
                    "completed_count": 0,
                    "skipped_early_count": 0,
                    "error_count": 0,
                    "dropped_frames_total": 0,
                    "silence_sec_total": 0.0,
                },
            )
            g["play_count"] += 1
            g["total_duration_sec"] = round(g["total_duration_sec"] + float(r["actual_duration_sec"]), 2)
            g["air_times"].append(_fmt_hhmmss(r["started_at"]))
            st = r["completion_status"]
            if st == "COMPLETED":
                g["completed_count"] += 1
            elif st == "SKIPPED_EARLY":
                g["skipped_early_count"] += 1
            else:
                g["error_count"] += 1
            g["dropped_frames_total"] += int(r["dropped_frames"])
            g["silence_sec_total"] = round(g["silence_sec_total"] + float(r["audio_silence_sec"]), 2)

        by_ad = sorted(grouped.values(), key=lambda x: (-x["play_count"], x["title"]))
        return {
            "broadcast_date": str(broadcast_date),
            "channel_code": channel_code,
            "total_commercial_plays": len(rows),
            "unique_commercials": len(by_ad),
            "total_duration_sec": round(sum(float(r["actual_duration_sec"]) for r in rows), 2),
            "anomalies_count": sum(1 for r in rows if r["completion_status"] != "COMPLETED" or r["dropped_frames"] > 0 or r["audio_silence_count"] > 0),
            "by_commercial": by_ad,
            "events": [row_to_dict(r) for r in rows],
        }

    @app.get("/api/v1/reports/daily-overlays", tags=["Reports"])
    async def report_daily_overlays(
        broadcast_date: date = Query(default_factory=lambda: datetime.now(timezone.utc).date()),
        channel_code: str = Query(default="Semerkand_HD"),
        overlay_type: Optional[str] = Query(default=None),
        _auth: Any = require_roles("admin", "controller", "transfer", "web"),
    ):
        pool = get_pool()
        async with pool.acquire() as conn:
            if overlay_type:
                rows = await conn.fetch(
                    """
                    SELECT * FROM overlay_events
                    WHERE broadcast_date = $1 AND channel_code = $2 AND overlay_type = $3
                    ORDER BY started_at ASC
                    """,
                    broadcast_date, channel_code, overlay_type.upper(),
                )
            else:
                rows = await conn.fetch(
                    """
                    SELECT * FROM overlay_events
                    WHERE broadcast_date = $1 AND channel_code = $2
                    ORDER BY started_at ASC
                    """,
                    broadcast_date, channel_code,
                )

        grouped: dict[str, dict[str, Any]] = {}
        for r in rows:
            key = f"{r['overlay_type']}|{r['asset_name']}"
            g = grouped.setdefault(
                key,
                {
                    "overlay_type": r["overlay_type"],
                    "asset_name": r["asset_name"],
                    "play_count": 0,
                    "total_duration_sec": 0.0,
                    "air_times": [],
                    "during_clips": [],
                    "error_count": 0,
                },
            )
            g["play_count"] += 1
            g["total_duration_sec"] = round(g["total_duration_sec"] + float(r["duration_sec"]), 2)
            g["air_times"].append(_fmt_hhmmss(r["started_at"]))
            if r["during_clip_title"] and r["during_clip_title"] not in g["during_clips"]:
                g["during_clips"].append(r["during_clip_title"])
            if r["status"] != "OK":
                g["error_count"] += 1

        return {
            "broadcast_date": str(broadcast_date),
            "channel_code": channel_code,
            "overlay_type": overlay_type,
            "total_events": len(rows),
            "by_asset": sorted(grouped.values(), key=lambda x: (x["overlay_type"], -x["play_count"])),
            "events": [row_to_dict(r) for r in rows],
        }

    @app.get("/api/v1/reports/daily-technical", tags=["Reports"])
    async def report_daily_technical(
        broadcast_date: date = Query(default_factory=lambda: datetime.now(timezone.utc).date()),
        channel_code: str = Query(default="Semerkand_HD"),
        _auth: Any = require_roles("admin", "controller", "transfer", "web"),
    ):
        pool = get_pool()
        async with pool.acquire() as conn:
            rows = await conn.fetch(
                """
                SELECT * FROM technical_events
                WHERE broadcast_date = $1 AND channel_code = $2
                ORDER BY created_at DESC
                LIMIT 500
                """,
                broadcast_date, channel_code,
            )
            summary_rows = await conn.fetch(
                """
                SELECT
                    event_type,
                    severity,
                    COUNT(*) AS event_count,
                    ROUND(SUM(duration_sec)::numeric, 2) AS total_duration_sec,
                    ROUND(MAX(metric_value)::numeric, 2) AS max_metric_value
                FROM technical_events
                WHERE broadcast_date = $1 AND channel_code = $2
                GROUP BY event_type, severity
                ORDER BY event_count DESC
                """,
                broadcast_date, channel_code,
            )
        return {
            "broadcast_date": str(broadcast_date),
            "channel_code": channel_code,
            "total_events": len(rows),
            "summary_by_type": [row_to_dict(r) for r in summary_rows],
            "events": [row_to_dict(r) for r in rows],
        }

    @app.get("/api/v1/reports/daily-system", tags=["Reports"])
    async def report_daily_system(
        broadcast_date: date = Query(default_factory=lambda: datetime.now(timezone.utc).date()),
        component: Optional[str] = Query(default=None),
        _auth: Any = require_roles("admin", "controller", "transfer", "web"),
    ):
        pool = get_pool()
        async with pool.acquire() as conn:
            if component:
                rows = await conn.fetch(
                    """
                    SELECT * FROM system_events
                    WHERE broadcast_date = $1 AND component = $2
                    ORDER BY created_at DESC
                    LIMIT 500
                    """,
                    broadcast_date, component.upper(),
                )
            else:
                rows = await conn.fetch(
                    """
                    SELECT * FROM system_events
                    WHERE broadcast_date = $1
                    ORDER BY created_at DESC
                    LIMIT 500
                    """,
                    broadcast_date,
                )
        return {
            "broadcast_date": str(broadcast_date),
            "component": component,
            "total_events": len(rows),
            "events": [row_to_dict(r) for r in rows],
        }

    @app.get("/api/v1/reports/overview", tags=["Reports"])
    async def report_overview(
        broadcast_date: date = Query(default_factory=lambda: datetime.now(timezone.utc).date()),
        channel_code: str = Query(default="Semerkand_HD"),
        _auth: Any = require_roles("admin", "controller", "transfer", "web"),
    ):
        pool = get_pool()
        async with pool.acquire() as conn:
            devices = await conn.fetch("SELECT * FROM devices ORDER BY device_type, device_id")
            clip_stats = await conn.fetchrow(
                """
                SELECT
                    COUNT(*) AS total_plays,
                    COUNT(*) FILTER (WHERE is_commercial = TRUE) AS commercial_plays,
                    ROUND(COALESCE(SUM(actual_duration_sec), 0)::numeric, 1) AS total_air_sec,
                    ROUND(COALESCE(SUM(actual_duration_sec) FILTER (WHERE is_commercial = TRUE), 0)::numeric, 1) AS commercial_air_sec,
                    COUNT(*) FILTER (WHERE completion_status != 'COMPLETED') AS anomaly_plays,
                    COALESCE(SUM(dropped_frames), 0) AS dropped_frames,
                    ROUND(COALESCE(SUM(audio_silence_sec), 0)::numeric, 1) AS silence_sec
                FROM as_run_events
                WHERE broadcast_date = $1 AND channel_code = $2
                """,
                broadcast_date, channel_code,
            )
            overlay_stats = await conn.fetch(
                """
                SELECT overlay_type, COUNT(*) AS cnt, ROUND(COALESCE(SUM(duration_sec), 0)::numeric, 1) AS total_sec
                FROM overlay_events
                WHERE broadcast_date = $1 AND channel_code = $2
                GROUP BY overlay_type
                """,
                broadcast_date, channel_code,
            )
            tech_count = await conn.fetchval(
                "SELECT COUNT(*) FROM technical_events WHERE broadcast_date = $1 AND channel_code = $2",
                broadcast_date, channel_code,
            )
            sys_err_count = await conn.fetchval(
                "SELECT COUNT(*) FROM system_events WHERE broadcast_date = $1 AND severity IN ('WARN','ERROR','CRITICAL')",
                broadcast_date,
            )
            transfer_stats = await conn.fetch(
                """
                SELECT status, COUNT(*) AS cnt
                FROM transfer_jobs
                WHERE broadcast_date = $1 AND channel_code = $2
                GROUP BY status
                """,
                broadcast_date, channel_code,
            )
        return {
            "broadcast_date": str(broadcast_date),
            "channel_code": channel_code,
            "devices": [row_to_dict(d) for d in devices],
            "as_run": row_to_dict(clip_stats) if clip_stats else {},
            "overlays": [row_to_dict(o) for o in overlay_stats],
            "technical_alarms_count": tech_count or 0,
            "system_warnings_count": sys_err_count or 0,
            "transfers": {r["status"]: r["cnt"] for r in transfer_stats},
        }

    # ======================== USER MANAGEMENT ENDPOINTS ========================

    @app.get("/api/v1/users", tags=["Users"])
    async def list_users(_auth: Any = require_roles("admin", "web")):
        pool = get_pool()
        async with pool.acquire() as conn:
            rows = await conn.fetch(
                "SELECT id, username, full_name, email, role, active, last_login_at, last_login_ip, created_at FROM users ORDER BY id"
            )
        return {"users": [row_to_dict(r) for r in rows]}

    @app.post("/api/v1/users", tags=["Users"])
    async def create_user(body: UserCreateIn, _auth: Any = require_roles("admin")):
        pool = get_pool()
        pw_hash = _hash_password(body.password) if body.password else ""
        async with pool.acquire() as conn:
            try:
                row = await conn.fetchrow(
                    """
                    INSERT INTO users (username, full_name, email, role, password_hash, active)
                    VALUES ($1,$2,$3,$4,$5,$6)
                    RETURNING id, username, full_name, email, role, active, created_at
                    """,
                    body.username.strip().lower(), body.full_name.strip(),
                    body.email.strip(), body.role, pw_hash, body.active,
                )
            except asyncpg.UniqueViolationError:
                raise HTTPException(status_code=409, detail="Bu kullanıcı adı zaten kayıtlı.")
        return {"user": row_to_dict(row)}

    @app.patch("/api/v1/users/{user_id}", tags=["Users"])
    async def patch_user(user_id: int, body: UserPatchIn, _auth: Any = require_roles("admin")):
        pool = get_pool()
        sets: list[str] = ["updated_at = NOW()"]
        params: list[Any] = []
        if body.full_name is not None:
            params.append(body.full_name.strip())
            sets.append(f"full_name = ${len(params)}")
        if body.email is not None:
            params.append(body.email.strip())
            sets.append(f"email = ${len(params)}")
        if body.role is not None:
            params.append(body.role)
            sets.append(f"role = ${len(params)}")
        if body.active is not None:
            params.append(body.active)
            sets.append(f"active = ${len(params)}")
        if body.password:
            params.append(_hash_password(body.password))
            sets.append(f"password_hash = ${len(params)}")

        params.append(user_id)
        async with pool.acquire() as conn:
            row = await conn.fetchrow(
                f"""
                UPDATE users SET {', '.join(sets)}
                WHERE id = ${len(params)}
                RETURNING id, username, full_name, email, role, active, updated_at
                """,
                *params,
            )
            if not row:
                raise HTTPException(status_code=404, detail="Kullanıcı bulunamadı.")
        return {"user": row_to_dict(row)}

    # ======================== LIST-BASED ROLLOVER AUTO-PURGE ========================

    @app.post("/api/v1/playlists/rollover-boundary", tags=["Playlists"])
    async def create_rollover_boundary(
        body: RolloverBoundaryIn,
        _auth: Any = require_roles("admin", "controller", "transfer"),
    ):
        pool = get_pool()
        async with pool.acquire() as conn:
            row = await conn.fetchrow(
                """
                INSERT INTO playlist_rollover_boundaries (
                    channel_code, broadcast_date, list_label, first_item_id, item_count, status
                )
                VALUES ($1,$2,$3,$4,$5,'PENDING')
                RETURNING *
                """,
                body.channel_code, body.broadcast_date, body.list_label,
                body.first_item_id.strip(), body.item_count,
            )
        return {"boundary": row_to_dict(row)}

    @app.get("/api/v1/playlists/rollover-boundaries", tags=["Playlists"])
    async def list_rollover_boundaries(
        channel_code: str = Query(default="Semerkand_HD"),
        status_filter: str = Query(default="PENDING", alias="status"),
        _auth: Any = require_roles("admin", "controller", "transfer", "web"),
    ):
        pool = get_pool()
        async with pool.acquire() as conn:
            rows = await conn.fetch(
                """
                SELECT * FROM playlist_rollover_boundaries
                WHERE channel_code = $1 AND status = $2
                ORDER BY id ASC
                LIMIT 50
                """,
                channel_code, status_filter.upper(),
            )
        return {"boundaries": [row_to_dict(r) for r in rows]}

    @app.post("/api/v1/playlists/rollover-boundaries/{boundary_id}/complete", tags=["Playlists"])
    async def complete_rollover_boundary(
        boundary_id: int,
        body: RolloverCompleteIn,
        _auth: Any = require_roles("admin", "controller", "transfer"),
    ):
        pool = get_pool()
        async with pool.acquire() as conn:
            row = await conn.fetchrow(
                """
                UPDATE playlist_rollover_boundaries
                SET status = $1, purged_count = $2, completed_at = NOW()
                WHERE id = $3
                RETURNING *
                """,
                body.status, body.purged_count, boundary_id,
            )
            if not row:
                raise HTTPException(status_code=404, detail="Rollover boundary not found")
        return {"boundary": row_to_dict(row)}
