-- Cordon Hive Hardware & Asset Management Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS assets (
    asset_id UUID PRIMARY KEY,
    asset_number TEXT NOT NULL,
    category TEXT NOT NULL,
    site_id TEXT NOT NULL,
    status TEXT NOT NULL,
    condition TEXT NOT NULL,
    manufacturer TEXT NULL,
    model TEXT NULL,
    serial_number TEXT NULL,
    serial_provenance TEXT NOT NULL,
    firmware_version TEXT NULL,
    location_label TEXT NULL,
    linked_device_id UUID NULL REFERENCES devices(device_id) ON DELETE SET NULL,
    allocated_user_sid TEXT NULL,
    acquired_at_utc TIMESTAMPTZ NULL,
    warranty_expires_at_utc TIMESTAMPTZ NULL,
    last_verified_at_utc TIMESTAMPTZ NULL,
    next_verification_due_utc TIMESTAMPTZ NULL,
    qr_label_revoked BOOLEAN NOT NULL DEFAULT FALSE,
    row_version BIGINT NOT NULL DEFAULT 1,
    notes TEXT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_assets_asset_number
    ON assets (lower(asset_number));

CREATE INDEX IF NOT EXISTS ix_assets_site_status
    ON assets (site_id, status, category);

CREATE INDEX IF NOT EXISTS ix_assets_allocated_user
    ON assets (allocated_user_sid)
    WHERE allocated_user_sid IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_assets_linked_device
    ON assets (linked_device_id)
    WHERE linked_device_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_assets_serial_number
    ON assets (lower(serial_number))
    WHERE serial_number IS NOT NULL;

CREATE TABLE IF NOT EXISTS asset_assignments (
    assignment_id UUID PRIMARY KEY,
    asset_id UUID NOT NULL REFERENCES assets(asset_id) ON DELETE CASCADE,
    assigned_user_sid TEXT NULL,
    assigned_device_id UUID NULL REFERENCES devices(device_id) ON DELETE SET NULL,
    location_label TEXT NULL,
    assigned_by_sid TEXT NOT NULL,
    reason TEXT NOT NULL,
    valid_from_utc TIMESTAMPTZ NOT NULL,
    valid_to_utc TIMESTAMPTZ NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_asset_assignments_active
    ON asset_assignments (asset_id)
    WHERE valid_to_utc IS NULL;

CREATE INDEX IF NOT EXISTS ix_asset_assignments_asset_valid_from
    ON asset_assignments (asset_id, valid_from_utc DESC);

CREATE TABLE IF NOT EXISTS asset_events (
    event_id UUID PRIMARY KEY,
    asset_id UUID NOT NULL REFERENCES assets(asset_id) ON DELETE CASCADE,
    event_type TEXT NOT NULL,
    previous_status TEXT NULL,
    new_status TEXT NULL,
    previous_location TEXT NULL,
    new_location TEXT NULL,
    actor_sid TEXT NOT NULL,
    reason TEXT NOT NULL,
    occurred_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_asset_events_asset_occurred
    ON asset_events (asset_id, occurred_at_utc DESC);
