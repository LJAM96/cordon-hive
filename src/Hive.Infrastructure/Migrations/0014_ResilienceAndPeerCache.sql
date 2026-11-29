-- Cordon Hive E11 Offline Resilience & E12 Optional Peer Package Cache Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS resilient_ingested_events (
    event_id UUID PRIMARY KEY,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    boot_id UUID NOT NULL,
    sequence_number BIGINT NOT NULL,
    item_type TEXT NOT NULL,
    source TEXT NOT NULL,
    schema_version INTEGER NOT NULL,
    is_critical BOOLEAN NOT NULL DEFAULT FALSE,
    occurred_at_utc TIMESTAMPTZ NOT NULL,
    received_at_utc TIMESTAMPTZ NOT NULL,
    payload_json JSONB NOT NULL,
    UNIQUE (device_id, boot_id, sequence_number)
);

CREATE INDEX IF NOT EXISTS ix_resilient_ingested_events_device_occurred
    ON resilient_ingested_events (device_id, occurred_at_utc DESC);

CREATE TABLE IF NOT EXISTS device_resilience_status (
    device_id UUID PRIMARY KEY REFERENCES devices(device_id) ON DELETE CASCADE,
    total_pending_count INTEGER NOT NULL DEFAULT 0,
    critical_pending_count INTEGER NOT NULL DEFAULT 0,
    routine_pending_count INTEGER NOT NULL DEFAULT 0,
    total_pending_bytes BIGINT NOT NULL DEFAULT 0,
    max_queue_bytes BIGINT NOT NULL DEFAULT 0,
    dropped_routine_count BIGINT NOT NULL DEFAULT 0,
    dropped_expired_count BIGINT NOT NULL DEFAULT 0,
    coalesced_count BIGINT NOT NULL DEFAULT 0,
    critical_persistence_degraded BOOLEAN NOT NULL DEFAULT FALSE,
    degraded_reason TEXT NULL,
    last_successful_sync_utc TIMESTAMPTZ NULL,
    oldest_pending_occurred_utc TIMESTAMPTZ NULL,
    captured_at_utc TIMESTAMPTZ NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE TABLE IF NOT EXISTS cache_hosts (
    device_id UUID PRIMARY KEY REFERENCES devices(device_id) ON DELETE CASCADE,
    hostname TEXT NOT NULL,
    site_id TEXT NOT NULL,
    security_zone TEXT NOT NULL,
    endpoint_uri TEXT NOT NULL,
    listen_interface TEXT NOT NULL,
    max_cache_bytes BIGINT NOT NULL,
    max_bandwidth_mbps INTEGER NOT NULL,
    redistribution_licence_ref TEXT NOT NULL,
    approved_by_user_sid TEXT NOT NULL,
    approved_at_utc TIMESTAMPTZ NOT NULL,
    status TEXT NOT NULL,
    is_quarantined BOOLEAN NOT NULL DEFAULT FALSE,
    quarantine_reason TEXT NULL,
    quarantined_at_utc TIMESTAMPTZ NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_cache_hosts_site_zone_status
    ON cache_hosts (site_id, security_zone, status);

CREATE TABLE IF NOT EXISTS cache_advertisements (
    advertisement_id UUID PRIMARY KEY,
    source_device_id UUID NOT NULL REFERENCES cache_hosts(device_id) ON DELETE CASCADE,
    site_id TEXT NOT NULL,
    package_id UUID NOT NULL,
    package_sha256 TEXT NOT NULL,
    verified_bytes BIGINT NOT NULL,
    chunk_size_bytes INTEGER NULL,
    signed_chunk_manifest_json JSONB NULL,
    advertised_at_utc TIMESTAMPTZ NOT NULL,
    expires_at_utc TIMESTAMPTZ NOT NULL,
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    UNIQUE (source_device_id, package_sha256)
);

CREATE INDEX IF NOT EXISTS ix_cache_advertisements_site_digest
    ON cache_advertisements (site_id, package_sha256)
    WHERE is_active = TRUE;

CREATE TABLE IF NOT EXISTS transfer_grants (
    grant_id UUID PRIMARY KEY,
    source_device_id UUID NOT NULL,
    source_endpoint_uri TEXT NOT NULL,
    source_certificate_thumbprint TEXT NOT NULL,
    receiver_device_id UUID NOT NULL,
    site_id TEXT NOT NULL,
    security_zone TEXT NOT NULL,
    package_id UUID NOT NULL,
    package_sha256 TEXT NOT NULL,
    max_bytes BIGINT NOT NULL,
    nonce TEXT NOT NULL UNIQUE,
    policy_revision BIGINT NOT NULL,
    issued_at_utc TIMESTAMPTZ NOT NULL,
    expires_at_utc TIMESTAMPTZ NOT NULL,
    signature_base64 TEXT NOT NULL,
    key_id TEXT NOT NULL,
    is_revoked BOOLEAN NOT NULL DEFAULT FALSE,
    revoked_reason TEXT NULL,
    revoked_at_utc TIMESTAMPTZ NULL
);

CREATE INDEX IF NOT EXISTS ix_transfer_grants_active_expiry
    ON transfer_grants (expires_at_utc)
    WHERE is_revoked = FALSE;

CREATE TABLE IF NOT EXISTS transfer_events (
    event_id UUID PRIMARY KEY,
    grant_id UUID NOT NULL,
    source_device_id UUID NOT NULL,
    receiver_device_id UUID NOT NULL,
    site_id TEXT NOT NULL,
    package_id UUID NOT NULL,
    package_sha256 TEXT NOT NULL,
    bytes_transferred BIGINT NOT NULL,
    duration_ms BIGINT NOT NULL,
    used_central_fallback BOOLEAN NOT NULL DEFAULT FALSE,
    outcome TEXT NOT NULL,
    reason_code TEXT NULL,
    correlation_id TEXT NOT NULL,
    occurred_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_transfer_events_site_occurred
    ON transfer_events (site_id, occurred_at_utc DESC);
