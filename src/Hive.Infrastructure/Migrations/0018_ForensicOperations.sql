-- Cordon Hive Forensic Operations Monitoring Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS forensic_adapters (
    adapter_id UUID PRIMARY KEY,
    product_name TEXT NOT NULL,
    product_version TEXT NOT NULL,
    adapter_source TEXT NOT NULL,
    schema_version TEXT NOT NULL,
    supports_confirmed_status BOOLEAN NOT NULL DEFAULT FALSE,
    supports_progress BOOLEAN NOT NULL DEFAULT FALSE,
    supports_eta BOOLEAN NOT NULL DEFAULT FALSE,
    polling_budget_seconds INTEGER NOT NULL DEFAULT 15,
    is_approved BOOLEAN NOT NULL DEFAULT FALSE,
    updated_at_utc TIMESTAMPTZ NOT NULL,
    UNIQUE (product_name, product_version, adapter_source)
);

CREATE TABLE IF NOT EXISTS forensic_operations (
    operation_id UUID PRIMARY KEY,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    site_id TEXT NOT NULL,
    adapter_source TEXT NOT NULL,
    product_name TEXT NOT NULL,
    product_version TEXT NOT NULL,
    operation_type TEXT NOT NULL,
    status TEXT NOT NULL,
    confidence TEXT NOT NULL,
    last_sequence BIGINT NOT NULL,
    progress_percent DOUBLE PRECISION NULL,
    eta_seconds INTEGER NULL,
    eta_methodology TEXT NULL,
    phase_name TEXT NULL,
    safe_error_category TEXT NULL,
    protection_lease_id UUID NULL,
    protection_lock_active BOOLEAN NOT NULL DEFAULT TRUE,
    started_at_utc TIMESTAMPTZ NOT NULL,
    last_updated_at_utc TIMESTAMPTZ NOT NULL,
    last_progress_changed_at_utc TIMESTAMPTZ NOT NULL,
    completed_at_utc TIMESTAMPTZ NULL
);

CREATE INDEX IF NOT EXISTS ix_forensic_operations_device_lock
    ON forensic_operations (device_id, protection_lock_active);

CREATE TABLE IF NOT EXISTS forensic_operation_events (
    event_id UUID PRIMARY KEY,
    operation_id UUID NOT NULL REFERENCES forensic_operations(operation_id) ON DELETE CASCADE,
    sequence BIGINT NOT NULL,
    status TEXT NOT NULL,
    confidence TEXT NOT NULL,
    progress_percent DOUBLE PRECISION NULL,
    eta_seconds INTEGER NULL,
    occurred_at_utc TIMESTAMPTZ NOT NULL,
    UNIQUE (operation_id, sequence)
);
