-- Broadcast Playout Orchestrator & Transfer Pipeline Database Schema
-- Target: PostgreSQL 16 (Docker on 192.168.100.82)
-- Designed for Master (192.168.3.206) today and seamless Backup (192.168.3.207) redundancy later.

CREATE EXTENSION IF NOT EXISTS "pgcrypto";

-- 1. Registered Broadcast Nodes (Engines, Transfer Workers, Controllers)
CREATE TABLE IF NOT EXISTS devices (
    device_id          TEXT PRIMARY KEY,              -- e.g. 'playout-206-master', 'transfer-202', 'mcr-ctrl-01'
    display_name       TEXT NOT NULL,
    device_type        TEXT NOT NULL,                 -- 'ENGINE' | 'TRANSFER_SERVICE' | 'CONTROLLER'
    role               TEXT NOT NULL DEFAULT 'MASTER',-- 'MASTER' | 'BACKUP' | 'WORKER' | 'OPERATOR'
    channel_code       TEXT NOT NULL DEFAULT 'Semerkand_HD',
    ip_address         TEXT NOT NULL,
    control_port       INTEGER DEFAULT 9550,
    target_clips_unc   TEXT DEFAULT '',               -- e.g. '\\192.168.3.206\ClipsSemTV'
    sdi_channel        INTEGER DEFAULT 1,
    active             BOOLEAN NOT NULL DEFAULT TRUE,
    status             TEXT NOT NULL DEFAULT 'OFFLINE', -- 'ONLINE' | 'DEGRADED' | 'OFFLINE'
    last_seen_at       TIMESTAMPTZ,
    telemetry_json     JSONB NOT NULL DEFAULT '{}'::jsonb,
    created_at         TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at         TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- Seed initial test topology (easily extended with Backup 207 later!)
INSERT INTO devices (device_id, display_name, device_type, role, channel_code, ip_address, control_port, target_clips_unc, sdi_channel)
VALUES
    ('playout-206-master', 'Dell EMC Playout Master (206)', 'ENGINE', 'MASTER', 'Semerkand_HD', '192.168.3.206', 9550, '\\192.168.3.206\ClipsSemTV', 1),
    ('transfer-202',       'Broadcast Transfer Service (202)', 'TRANSFER_SERVICE', 'WORKER', 'Semerkand_HD', '192.168.3.202', 0, '', 0)
ON CONFLICT (device_id) DO NOTHING;

-- 2. Daily Broadcast Playlists (Versioned by manifest SHA-256)
CREATE TABLE IF NOT EXISTS daily_playlists (
    id                  BIGSERIAL PRIMARY KEY,
    broadcast_date      DATE NOT NULL,
    channel_code        TEXT NOT NULL,                -- 'Semerkand_HD' | 'Semerkand_WAY'
    channel_name        TEXT NOT NULL DEFAULT '',
    list_code           TEXT NOT NULL DEFAULT 'A',
    source_dir          TEXT NOT NULL DEFAULT '',
    manifest_file_name  TEXT NOT NULL DEFAULT '',
    manifest_sha256     TEXT NOT NULL,
    version_no          INTEGER NOT NULL DEFAULT 1,
    total_rows          INTEGER NOT NULL DEFAULT 0,
    unique_files_count  INTEGER NOT NULL DEFAULT 0,
    published_by        TEXT NOT NULL DEFAULT '',
    loaded_by_user      TEXT NOT NULL DEFAULT '',
    loaded_by_device    TEXT NOT NULL DEFAULT '',
    is_current          BOOLEAN NOT NULL DEFAULT TRUE,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    UNIQUE (broadcast_date, channel_code, list_code, version_no)
);

CREATE INDEX IF NOT EXISTS idx_daily_playlists_lookup
    ON daily_playlists (broadcast_date DESC, channel_code, is_current);

-- 3. Daily Playlist Items & As-Run Tracking
CREATE TABLE IF NOT EXISTS playlist_items (
    id                   BIGSERIAL PRIMARY KEY,
    playlist_id          BIGINT NOT NULL REFERENCES daily_playlists(id) ON DELETE CASCADE,
    order_no             INTEGER NOT NULL,
    start_time           TEXT NOT NULL DEFAULT '',    -- '00:28:27'
    end_time             TEXT NOT NULL DEFAULT '',
    duration_sec         INTEGER NOT NULL DEFAULT 0,
    row_type             TEXT NOT NULL DEFAULT 'PROGRAM',
    title                TEXT NOT NULL,
    program_title        TEXT NOT NULL DEFAULT '',
    category             TEXT NOT NULL DEFAULT '',
    lpl_file_id          TEXT NOT NULL,               -- Target filename base on 206 (<lpl_file_id>.mxf)
    logo_name            TEXT NOT NULL DEFAULT '',
    mam_file_id          INTEGER,
    physical_file_name   TEXT NOT NULL DEFAULT '',
    smb_highres_path     TEXT NOT NULL DEFAULT '',
    expected_size_bytes  BIGINT NOT NULL DEFAULT 0,
    codec                TEXT NOT NULL DEFAULT '',
    resolution           TEXT NOT NULL DEFAULT '',
    file_status          TEXT NOT NULL DEFAULT 'UNKNOWN', -- 'READY' | 'MISSING' | 'TRANSFERRING' | 'ERROR'
    playout_status       TEXT NOT NULL DEFAULT 'PENDING', -- 'PENDING' | 'CUED' | 'ON_AIR' | 'DONE' | 'SKIPPED' | 'ERROR'
    actual_aired_at      TIMESTAMPTZ,
    aired_frames         BIGINT DEFAULT 0,
    last_error           TEXT NOT NULL DEFAULT '',
    updated_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    UNIQUE (playlist_id, order_no)
);

CREATE INDEX IF NOT EXISTS idx_playlist_items_file
    ON playlist_items (playlist_id, lpl_file_id);

-- 4. Persistent Crash-Safe Transfer Job Queue (Lease + Retry + Verification)
CREATE TABLE IF NOT EXISTS transfer_jobs (
    id                   BIGSERIAL PRIMARY KEY,
    playlist_id          BIGINT REFERENCES daily_playlists(id) ON DELETE SET NULL,
    broadcast_date       DATE NOT NULL,
    channel_code         TEXT NOT NULL,
    target_device_id     TEXT NOT NULL REFERENCES devices(device_id),
    mam_file_id          INTEGER,
    lpl_file_id          TEXT NOT NULL,
    target_file_name     TEXT NOT NULL,               -- e.g. 'SEMERKAND_intro_v3_2014.mxf'
    source_path_hint     TEXT NOT NULL DEFAULT '',    -- From manifest smbHighResUncPath
    resolved_source_path TEXT NOT NULL DEFAULT '',    -- Actual resolved source (MAM HighRes / Archive / Backup)
    dest_path            TEXT NOT NULL DEFAULT '',    -- e.g. '\\192.168.3.206\ClipsSemTV\SEMERKAND_intro_v3_2014.mxf'
    priority_air_time    TEXT NOT NULL DEFAULT '23:59:59', -- Earliest broadcast startTime transferred FIRST!
    status               TEXT NOT NULL DEFAULT 'QUEUED',
                         -- 'QUEUED' | 'CLAIMED' | 'COPYING' | 'VERIFYING' | 'COMPLETED' | 'ALREADY_EXISTS' | 'FAILED_RETRY' | 'DEAD_LETTER' | 'DEFERRED_ON_AIR' | 'CANCELLED'
    expected_size_bytes  BIGINT NOT NULL DEFAULT 0,
    bytes_copied         BIGINT NOT NULL DEFAULT 0,
    total_bytes          BIGINT NOT NULL DEFAULT 0,
    progress_pct         REAL NOT NULL DEFAULT 0.0,
    speed_mbps           REAL NOT NULL DEFAULT 0.0,
    source_sample_sha256 TEXT NOT NULL DEFAULT '',
    dest_sample_sha256   TEXT NOT NULL DEFAULT '',
    engine_probe_ok      BOOLEAN NOT NULL DEFAULT FALSE,
    attempt_count        INTEGER NOT NULL DEFAULT 0,
    max_attempts         INTEGER NOT NULL DEFAULT 5,
    next_retry_at        TIMESTAMPTZ,
    worker_node          TEXT NOT NULL DEFAULT '',    -- Which 202 worker claimed this job
    lease_expires_at     TIMESTAMPTZ,                 -- Watchdog recovers if NOW() > lease_expires_at
    requested_by_user    TEXT NOT NULL DEFAULT '',
    requested_by_device  TEXT NOT NULL DEFAULT '',
    requested_by_ip      TEXT NOT NULL DEFAULT '',
    last_error           TEXT NOT NULL DEFAULT '',
    created_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    started_at           TIMESTAMPTZ,
    completed_at         TIMESTAMPTZ,
    updated_at           TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_transfer_jobs_queue
    ON transfer_jobs (status, priority_air_time, id);

CREATE INDEX IF NOT EXISTS idx_transfer_jobs_target_file
    ON transfer_jobs (target_device_id, target_file_name, status);

CREATE INDEX IF NOT EXISTS idx_transfer_jobs_lease
    ON transfer_jobs (lease_expires_at)
    WHERE status IN ('CLAIMED', 'COPYING', 'VERIFYING');

-- 5. Immutable Audit & Error Log (Who / Which Device / Which Service / Detailed Error)
CREATE TABLE IF NOT EXISTS audit_logs (
    id               BIGSERIAL PRIMARY KEY,
    created_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    severity         TEXT NOT NULL DEFAULT 'INFO',    -- 'INFO' | 'WARN' | 'ERROR' | 'CRITICAL'
    category         TEXT NOT NULL DEFAULT 'SYSTEM',  -- 'PLAYLIST' | 'TRANSFER' | 'ENGINE' | 'SECURITY' | 'WATCHDOG'
    action           TEXT NOT NULL,
    actor_user       TEXT NOT NULL DEFAULT '',
    actor_device     TEXT NOT NULL DEFAULT '',
    actor_ip         TEXT NOT NULL DEFAULT '',
    service_node     TEXT NOT NULL DEFAULT '',
    target_device    TEXT NOT NULL DEFAULT '',
    ref_playlist_id  BIGINT,
    ref_job_id       BIGINT,
    message          TEXT NOT NULL,
    details_json     JSONB NOT NULL DEFAULT '{}'::jsonb
);

CREATE INDEX IF NOT EXISTS idx_audit_logs_recent
    ON audit_logs (created_at DESC);

CREATE INDEX IF NOT EXISTS idx_audit_logs_severity
    ON audit_logs (severity, created_at DESC);

-- ===========================================================================
-- V2.0: USERS, DETAILED AS-RUN (CLIP/COMMERCIAL), OVERLAYS, TECHNICAL & SYSTEM LOGS
-- ===========================================================================

-- 6. Users & Roles (Web Portal + MCR Controller Operators)
CREATE TABLE IF NOT EXISTS users (
    id              BIGSERIAL PRIMARY KEY,
    username        TEXT UNIQUE NOT NULL,
    full_name       TEXT NOT NULL DEFAULT '',
    email           TEXT NOT NULL DEFAULT '',
    role            TEXT NOT NULL DEFAULT 'VIEWER', -- 'ADMIN' | 'MCR_OPERATOR' | 'VIEWER'
    password_hash   TEXT NOT NULL DEFAULT '',
    active          BOOLEAN NOT NULL DEFAULT TRUE,
    last_login_at   TIMESTAMPTZ,
    last_login_ip   TEXT NOT NULL DEFAULT '',
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 7. As-Run Clip & Commercial Proof-of-Play Events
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
    item_type             TEXT NOT NULL DEFAULT 'CLIP',     -- 'CLIP' | 'LIVE' | 'SLATE'
    is_commercial         BOOLEAN NOT NULL DEFAULT FALSE,   -- Reklam mı?
    logo_file             TEXT NOT NULL DEFAULT '',
    started_at            TIMESTAMPTZ NOT NULL,
    ended_at              TIMESTAMPTZ NOT NULL,
    planned_duration_sec  DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    actual_duration_sec   DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    in_frame              BIGINT NOT NULL DEFAULT 0,
    out_frame             BIGINT NOT NULL DEFAULT -1,
    completion_status     TEXT NOT NULL DEFAULT 'COMPLETED', -- 'COMPLETED' | 'SKIPPED_EARLY' | 'FILE_MISSING' | 'DECODE_ERROR' | 'ABORTED_LIVE' | 'ABORTED_SLATE'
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

-- 8. Overlay Events (Bant Reklam, Logo, Saat, İmsakiye, Altyazı + Hangi Klipte Girdi)
CREATE TABLE IF NOT EXISTS overlay_events (
    id                    BIGSERIAL PRIMARY KEY,
    broadcast_date        DATE NOT NULL,
    channel_code          TEXT NOT NULL DEFAULT 'Semerkand_HD',
    device_id             TEXT NOT NULL DEFAULT 'playout-206-master',
    overlay_type          TEXT NOT NULL,                    -- 'BANNER' | 'LOGO' | 'CLOCK' | 'IMSAKIYE' | 'SUBTITLE'
    asset_name            TEXT NOT NULL DEFAULT '',
    started_at            TIMESTAMPTZ NOT NULL,
    ended_at              TIMESTAMPTZ NOT NULL,
    duration_sec          DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    during_clip_title     TEXT NOT NULL DEFAULT '',
    during_clip_file_id   TEXT NOT NULL DEFAULT '',
    during_clip_tc        TEXT NOT NULL DEFAULT '',
    triggered_by          TEXT NOT NULL DEFAULT 'OPERATOR', -- 'AUTO_RULE' | 'OPERATOR' | 'SCHEDULE'
    status                TEXT NOT NULL DEFAULT 'OK',       -- 'OK' | 'ERROR'
    error_message         TEXT NOT NULL DEFAULT '',
    meta_json             JSONB NOT NULL DEFAULT '{}'::jsonb,
    created_at            TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_overlay_date_type
    ON overlay_events (broadcast_date DESC, channel_code, overlay_type, started_at DESC);

-- 9. Technical Quality & Hardware Events (Drop, Sessizlik, Kayma, Genlock, SDI, Decoder)
CREATE TABLE IF NOT EXISTS technical_events (
    id                    BIGSERIAL PRIMARY KEY,
    created_at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    broadcast_date        DATE NOT NULL,
    channel_code          TEXT NOT NULL DEFAULT 'Semerkand_HD',
    device_id             TEXT NOT NULL DEFAULT 'playout-206-master',
    event_type            TEXT NOT NULL,                    -- 'FRAME_DROP' | 'AUDIO_SILENCE' | 'SYNC_JITTER' | 'GENLOCK_UNLOCK' | 'SDI_INPUT_LOST' | 'BYPASS_RELAY' | 'DECODER_ERROR' | 'FILE_MISSING' | 'DISK_LOW' | 'CPU_HIGH'
    severity              TEXT NOT NULL DEFAULT 'WARN',     -- 'INFO' | 'WARN' | 'ERROR' | 'CRITICAL'
    during_clip_title     TEXT NOT NULL DEFAULT '',
    during_clip_file_id   TEXT NOT NULL DEFAULT '',
    duration_sec          DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    metric_value          DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    message               TEXT NOT NULL,
    details_json          JSONB NOT NULL DEFAULT '{}'::jsonb
);

CREATE INDEX IF NOT EXISTS idx_technical_date_type
    ON technical_events (broadcast_date DESC, channel_code, event_type, created_at DESC);

-- 10. System, Controller & Service Health Events
CREATE TABLE IF NOT EXISTS system_events (
    id                    BIGSERIAL PRIMARY KEY,
    created_at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    broadcast_date        DATE NOT NULL,
    device_id             TEXT NOT NULL DEFAULT '',
    component             TEXT NOT NULL DEFAULT 'SYSTEM',   -- 'CONTROLLER' | 'TRANSFER_SERVICE' | 'ENGINE' | 'ORCHESTRATOR' | 'SMB' | 'MAM_DB'
    severity              TEXT NOT NULL DEFAULT 'INFO',     -- 'INFO' | 'WARN' | 'ERROR' | 'CRITICAL'
    event_type            TEXT NOT NULL DEFAULT 'STATUS',
    actor_user            TEXT NOT NULL DEFAULT '',
    message               TEXT NOT NULL,
    details_json          JSONB NOT NULL DEFAULT '{}'::jsonb
);

CREATE INDEX IF NOT EXISTS idx_system_events_date
    ON system_events (broadcast_date DESC, component, created_at DESC);

-- 11. List-Based Broadcast Rollover Boundaries (Auto-purge previous day's DONE items only AFTER new list starts airing!)
CREATE TABLE IF NOT EXISTS playlist_rollover_boundaries (
    id              BIGSERIAL PRIMARY KEY,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    channel_code    TEXT NOT NULL DEFAULT 'Semerkand_HD',
    broadcast_date  TEXT NOT NULL DEFAULT '',
    list_label      TEXT NOT NULL DEFAULT '',
    first_item_id   TEXT NOT NULL,
    item_count      INTEGER NOT NULL DEFAULT 0,
    status          TEXT NOT NULL DEFAULT 'PENDING',
    purged_count    INTEGER NOT NULL DEFAULT 0,
    completed_at    TIMESTAMPTZ
);

CREATE INDEX IF NOT EXISTS idx_rollover_pending
    ON playlist_rollover_boundaries (channel_code, status, id);
