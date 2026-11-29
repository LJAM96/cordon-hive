-- PRAGMA journal_mode = wal
-- Queried from live AgentLocalStore initialization via sqlite_master

-- index: ix_outbound_queue_coalesce_key
CREATE INDEX ix_outbound_queue_coalesce_key
    ON outbound_queue (coalesce_key)
    WHERE coalesce_key IS NOT NULL;

-- table: device_state
CREATE TABLE device_state (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    device_id TEXT NULL,
    site_id TEXT NULL,
    certificate_thumbprint TEXT NULL,
    enrollment_state TEXT NOT NULL,
    policy_revision INTEGER NOT NULL,
    last_heartbeat_utc TEXT NULL,
    protected_mode_active INTEGER NOT NULL DEFAULT 0,
    updated_at_utc TEXT NOT NULL
);

-- table: outbound_queue
CREATE TABLE outbound_queue (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    item_type TEXT NOT NULL,
    coalesce_key TEXT NULL,
    is_critical INTEGER NOT NULL DEFAULT 0,
    payload_json TEXT NOT NULL,
    created_at_utc TEXT NOT NULL,
    retry_count INTEGER NOT NULL DEFAULT 0,
    event_id TEXT NULL,
    boot_id TEXT NULL,
    sequence_number INTEGER NOT NULL DEFAULT 0,
    source TEXT NOT NULL DEFAULT 'agent',
    schema_version INTEGER NOT NULL DEFAULT 1,
    payload_bytes INTEGER NOT NULL DEFAULT 0,
    occurred_at_utc TEXT NULL
);

-- table: queue_metrics
CREATE TABLE queue_metrics (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    dropped_routine_count INTEGER NOT NULL DEFAULT 0,
    dropped_expired_count INTEGER NOT NULL DEFAULT 0,
    coalesced_count INTEGER NOT NULL DEFAULT 0,
    critical_persistence_degraded INTEGER NOT NULL DEFAULT 0,
    degraded_reason TEXT NULL,
    last_successful_sync_utc TEXT NULL,
    last_central_timestamp_utc TEXT NULL,
    updated_at_utc TEXT NOT NULL
);

-- table: sync_cursor
CREATE TABLE sync_cursor (
    stream_name TEXT PRIMARY KEY,
    cursor_value TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL
);
