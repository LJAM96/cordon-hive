-- Cordon Hive Signed Component Lifecycle: Releases, Update Rings, Rollback Permits, Attempts & Events Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS component_releases (
    release_id UUID PRIMARY KEY,
    component TEXT NOT NULL,
    version TEXT NOT NULL,
    architecture TEXT NOT NULL,
    monotonic_sequence BIGINT NOT NULL,
    min_os_build INTEGER NOT NULL,
    min_server_protocol_version TEXT NOT NULL,
    max_server_protocol_version TEXT NOT NULL,
    min_ipc_version INTEGER NOT NULL,
    package_id UUID NOT NULL,
    package_sha256 TEXT NOT NULL,
    package_size_bytes BIGINT NOT NULL,
    install_profile TEXT NOT NULL,
    expected_authenticode_thumbprint TEXT NULL,
    dependencies_json JSONB NOT NULL,
    recovery_reference TEXT NULL,
    valid_days INTEGER NOT NULL,
    approval_state TEXT NOT NULL,
    created_by_sid TEXT NOT NULL,
    approved_by_sid TEXT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    approved_at_utc TIMESTAMPTZ NULL,
    signed_envelope_json JSONB NULL,
    is_revoked BOOLEAN NOT NULL DEFAULT FALSE,
    revocation_reason TEXT NULL,
    revoked_by_sid TEXT NULL,
    revoked_at_utc TIMESTAMPTZ NULL,
    CONSTRAINT uq_component_releases_component_arch_seq UNIQUE (component, architecture, monotonic_sequence)
);

CREATE INDEX IF NOT EXISTS ix_component_releases_component_seq
    ON component_releases (component, monotonic_sequence DESC);

CREATE INDEX IF NOT EXISTS ix_component_releases_approval_state
    ON component_releases (approval_state, is_revoked);

CREATE TABLE IF NOT EXISTS update_rings (
    ring_id UUID PRIMARY KEY,
    name TEXT NOT NULL,
    site_id TEXT NOT NULL,
    stage TEXT NOT NULL,
    max_concurrent_devices INTEGER NOT NULL,
    failure_pause_threshold INTEGER NOT NULL,
    is_paused BOOLEAN NOT NULL DEFAULT FALSE,
    failure_count INTEGER NOT NULL DEFAULT 0,
    created_at_utc TIMESTAMPTZ NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL,
    CONSTRAINT uq_update_rings_site_name UNIQUE (site_id, name)
);

CREATE INDEX IF NOT EXISTS ix_update_rings_site_stage
    ON update_rings (site_id, stage);

CREATE TABLE IF NOT EXISTS component_rollback_permits (
    permit_id UUID PRIMARY KEY,
    target_device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    target_release_id UUID NOT NULL REFERENCES component_releases(release_id) ON DELETE CASCADE,
    component TEXT NOT NULL,
    from_sequence BIGINT NOT NULL,
    to_sequence BIGINT NOT NULL,
    reason TEXT NOT NULL,
    approved_by_sid TEXT NOT NULL,
    issued_at_utc TIMESTAMPTZ NOT NULL,
    expires_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_component_rollback_permits_device_release
    ON component_rollback_permits (target_device_id, target_release_id, expires_at_utc DESC);

CREATE TABLE IF NOT EXISTS component_update_attempts (
    attempt_id UUID PRIMARY KEY,
    release_id UUID NOT NULL REFERENCES component_releases(release_id) ON DELETE CASCADE,
    ring_id UUID NOT NULL REFERENCES update_rings(ring_id) ON DELETE CASCADE,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    component TEXT NOT NULL,
    version TEXT NOT NULL,
    monotonic_sequence BIGINT NOT NULL,
    state TEXT NOT NULL,
    last_reason_code TEXT NULL,
    rollback_permit_id UUID NULL REFERENCES component_rollback_permits(permit_id) ON DELETE SET NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_component_update_attempts_active_device_release
    ON component_update_attempts (device_id, release_id)
    WHERE state IN ('Pending', 'Downloading', 'Staged', 'Deferred', 'Installing', 'Verifying');

CREATE INDEX IF NOT EXISTS ix_component_update_attempts_device_state
    ON component_update_attempts (device_id, state);

CREATE INDEX IF NOT EXISTS ix_component_update_attempts_ring_id
    ON component_update_attempts (ring_id);

CREATE INDEX IF NOT EXISTS ix_component_update_attempts_release_id
    ON component_update_attempts (release_id);

CREATE TABLE IF NOT EXISTS component_update_events (
    event_id UUID PRIMARY KEY,
    attempt_id UUID NOT NULL REFERENCES component_update_attempts(attempt_id) ON DELETE CASCADE,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    state TEXT NOT NULL,
    reason_code TEXT NOT NULL,
    observed_version TEXT NULL,
    local_safety_state_preserved BOOLEAN NOT NULL,
    message TEXT NULL,
    occurred_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_component_update_events_attempt_occurred
    ON component_update_events (attempt_id, occurred_at_utc ASC);
