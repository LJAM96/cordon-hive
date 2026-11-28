-- Cordon Hive Power / Wake-on-LAN: Capabilities, Requests & Relay Attempts Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS wake_capabilities (
    device_id UUID PRIMARY KEY REFERENCES devices(device_id) ON DELETE CASCADE,
    site_id TEXT NOT NULL,
    interface_name TEXT NOT NULL,
    mac_address TEXT NOT NULL,
    subnet_cidr TEXT NOT NULL,
    broadcast_address TEXT NOT NULL,
    sleep_capability TEXT NOT NULL,
    hibernate_capability TEXT NOT NULL,
    shutdown_capability TEXT NOT NULL,
    is_wired_ethernet BOOLEAN NOT NULL DEFAULT FALSE,
    is_approved BOOLEAN NOT NULL DEFAULT FALSE,
    is_approved_relay BOOLEAN NOT NULL DEFAULT FALSE,
    relay_zone_tag TEXT NULL,
    approved_by_sid TEXT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_wake_capabilities_site_relay
    ON wake_capabilities (site_id, is_approved, is_approved_relay, is_wired_ethernet);

CREATE TABLE IF NOT EXISTS wake_requests (
    wake_request_id UUID PRIMARY KEY,
    target_device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    target_hostname TEXT NOT NULL,
    site_id TEXT NOT NULL,
    state TEXT NOT NULL,
    reason TEXT NOT NULL,
    requested_by_sid TEXT NOT NULL,
    assigned_relay_device_id UUID NULL REFERENCES devices(device_id) ON DELETE SET NULL,
    idempotency_key TEXT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    scheduled_for_utc TIMESTAMPTZ NULL,
    expires_at_utc TIMESTAMPTZ NOT NULL,
    sent_at_utc TIMESTAMPTZ NULL,
    confirmed_at_utc TIMESTAMPTZ NULL,
    follow_up_rdp_requested BOOLEAN NOT NULL DEFAULT FALSE,
    last_message TEXT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_wake_requests_site_target_idempotency
    ON wake_requests (site_id, target_device_id, idempotency_key)
    WHERE idempotency_key IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_wake_requests_target_created
    ON wake_requests (target_device_id, created_at_utc DESC);

CREATE INDEX IF NOT EXISTS ix_wake_requests_relay_state
    ON wake_requests (assigned_relay_device_id, state, expires_at_utc);

CREATE INDEX IF NOT EXISTS ix_wake_requests_site_created
    ON wake_requests (site_id, created_at_utc DESC);

CREATE TABLE IF NOT EXISTS wake_attempts (
    attempt_id UUID PRIMARY KEY,
    wake_request_id UUID NOT NULL REFERENCES wake_requests(wake_request_id) ON DELETE CASCADE,
    permit_id UUID NOT NULL,
    relay_device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    outcome TEXT NOT NULL,
    message TEXT NULL,
    reported_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_wake_attempts_request_reported
    ON wake_attempts (wake_request_id, reported_at_utc DESC);

CREATE INDEX IF NOT EXISTS ix_wake_attempts_relay_reported
    ON wake_attempts (relay_device_id, reported_at_utc DESC);
