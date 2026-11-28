-- Cordon Hive Fleet Foundations: Hardware Inventory/Changes, Windows OS Policies/Exceptions, and Health Events/Rules (PostgreSQL)

CREATE TABLE IF NOT EXISTS hardware_observations (
    device_id UUID PRIMARY KEY REFERENCES devices(device_id) ON DELETE CASCADE,
    boot_id UUID NOT NULL,
    sequence BIGINT NOT NULL,
    observed_at_utc TIMESTAMPTZ NOT NULL,
    received_at_utc TIMESTAMPTZ NOT NULL,
    source TEXT NOT NULL,
    confidence TEXT NOT NULL,
    observation_json JSONB NOT NULL
);

CREATE TABLE IF NOT EXISTS hardware_changes (
    change_id UUID PRIMARY KEY,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    component_category TEXT NOT NULL,
    component_key TEXT NOT NULL,
    change_type TEXT NOT NULL,
    before_json TEXT NULL,
    after_json TEXT NULL,
    confidence TEXT NOT NULL,
    detected_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_hardware_changes_device_detected
    ON hardware_changes (device_id, detected_at_utc DESC);

CREATE TABLE IF NOT EXISTS os_observations (
    device_id UUID PRIMARY KEY REFERENCES devices(device_id) ON DELETE CASCADE,
    boot_id UUID NOT NULL,
    sequence BIGINT NOT NULL,
    observed_at_utc TIMESTAMPTZ NOT NULL,
    received_at_utc TIMESTAMPTZ NOT NULL,
    edition TEXT NULL,
    architecture TEXT NULL,
    display_version TEXT NULL,
    build_number INTEGER NULL,
    ubr INTEGER NULL,
    install_date_utc TIMESTAMPTZ NULL,
    observed_kbs_json JSONB NOT NULL,
    pending_restart BOOLEAN NULL,
    bitlocker_status TEXT NOT NULL,
    source TEXT NOT NULL,
    confidence TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS os_policies (
    policy_id UUID PRIMARY KEY,
    name TEXT NOT NULL,
    scope_site_id TEXT NOT NULL,
    target_edition TEXT NULL,
    target_architecture TEXT NULL,
    min_build_number INTEGER NOT NULL,
    min_ubr INTEGER NOT NULL,
    max_build_number INTEGER NULL,
    max_ubr INTEGER NULL,
    required_kbs_json JSONB NOT NULL,
    state TEXT NOT NULL,
    revision INTEGER NOT NULL,
    effective_from_utc TIMESTAMPTZ NOT NULL,
    effective_until_utc TIMESTAMPTZ NULL,
    created_by_sid TEXT NOT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_os_policies_state_scope
    ON os_policies (state, scope_site_id);

CREATE TABLE IF NOT EXISTS os_exceptions (
    exception_id UUID PRIMARY KEY,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    policy_id UUID NOT NULL REFERENCES os_policies(policy_id) ON DELETE CASCADE,
    reason TEXT NOT NULL,
    approved_by_sid TEXT NOT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    expires_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_os_exceptions_device_expires
    ON os_exceptions (device_id, expires_at_utc DESC);

CREATE INDEX IF NOT EXISTS ix_os_exceptions_policy_id
    ON os_exceptions (policy_id);

CREATE TABLE IF NOT EXISTS health_events (
    event_record_id UUID PRIMARY KEY,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    fingerprint TEXT NOT NULL,
    channel TEXT NOT NULL,
    provider TEXT NOT NULL,
    event_id INTEGER NOT NULL,
    level TEXT NOT NULL,
    category TEXT NOT NULL,
    sanitised_reason TEXT NOT NULL,
    record_id BIGINT NOT NULL,
    channel_generation BIGINT NOT NULL,
    occurred_at_utc TIMESTAMPTZ NOT NULL,
    occurrence_count INTEGER NOT NULL DEFAULT 1,
    received_at_utc TIMESTAMPTZ NOT NULL,
    CONSTRAINT uq_health_events_device_fingerprint UNIQUE (device_id, fingerprint)
);

CREATE INDEX IF NOT EXISTS ix_health_events_device_occurred
    ON health_events (device_id, occurred_at_utc DESC);

CREATE TABLE IF NOT EXISTS health_rules (
    rule_id UUID PRIMARY KEY,
    channel TEXT NOT NULL,
    provider TEXT NOT NULL,
    event_id INTEGER NOT NULL,
    category TEXT NOT NULL,
    severity TEXT NOT NULL,
    window_minutes INTEGER NOT NULL,
    threshold_count INTEGER NOT NULL,
    is_enabled BOOLEAN NOT NULL DEFAULT TRUE,
    created_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_health_rules_enabled_match
    ON health_rules (is_enabled, channel, provider, event_id);

CREATE TABLE IF NOT EXISTS device_health_states (
    device_id UUID PRIMARY KEY REFERENCES devices(device_id) ON DELETE CASCADE,
    last_log_gap_at_utc TIMESTAMPTZ NULL,
    last_gap_reason TEXT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);
