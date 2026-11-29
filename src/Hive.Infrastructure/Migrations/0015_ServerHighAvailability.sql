-- Cordon Hive E13 Optional Server High Availability Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS cluster_fencing_state (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    primary_node_id TEXT NOT NULL,
    cluster_state TEXT NOT NULL,
    fencing_epoch BIGINT NOT NULL DEFAULT 1,
    deployments_paused BOOLEAN NOT NULL DEFAULT FALSE,
    deployments_pause_reason TEXT NULL,
    deployments_paused_at_utc TIMESTAMPTZ NULL,
    deployments_paused_by_sid TEXT NULL,
    peer_cache_kill_switch BOOLEAN NOT NULL DEFAULT FALSE,
    peer_cache_kill_reason TEXT NULL,
    peer_cache_kill_updated_utc TIMESTAMPTZ NULL,
    last_failover_utc TIMESTAMPTZ NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE TABLE IF NOT EXISTS worker_leases (
    lease_name TEXT PRIMARY KEY,
    holder_instance_id TEXT NOT NULL,
    fencing_epoch BIGINT NOT NULL,
    acquired_at_utc TIMESTAMPTZ NOT NULL,
    expires_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_worker_leases_expires
    ON worker_leases (expires_at_utc);

CREATE TABLE IF NOT EXISTS replication_health_snapshots (
    standby_node_id TEXT PRIMARY KEY,
    replication_mode TEXT NOT NULL,
    standby_lag_seconds DOUBLE PRECISION NOT NULL,
    standby_lag_bytes BIGINT NOT NULL,
    wal_retained_bytes BIGINT NOT NULL,
    slot_active BOOLEAN NOT NULL,
    last_independent_backup_utc TIMESTAMPTZ NULL,
    last_pitr_checkpoint_utc TIMESTAMPTZ NULL,
    artifact_consistent BOOLEAN NOT NULL,
    escrow_key_consistent BOOLEAN NOT NULL,
    alerts_json JSONB NOT NULL,
    reported_at_utc TIMESTAMPTZ NOT NULL
);

CREATE TABLE IF NOT EXISTS ha_failover_drills (
    drill_id UUID PRIMARY KEY,
    drill_type TEXT NOT NULL,
    measured_rpo_seconds DOUBLE PRECISION NOT NULL,
    measured_rto_seconds DOUBLE PRECISION NOT NULL,
    target_rpo_seconds DOUBLE PRECISION NOT NULL,
    target_rto_seconds DOUBLE PRECISION NOT NULL,
    meets_rpo BOOLEAN NOT NULL,
    meets_rto BOOLEAN NOT NULL,
    artifact_verified BOOLEAN NOT NULL,
    escrow_key_version_verified BOOLEAN NOT NULL,
    no_duplicate_privileged_effects BOOLEAN NOT NULL,
    conducted_by_sid TEXT NOT NULL,
    notes TEXT NOT NULL,
    recorded_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_ha_failover_drills_recorded_desc
    ON ha_failover_drills (recorded_at_utc DESC);
