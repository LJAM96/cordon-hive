-- Cordon Hive Software Centre & Self-Service Requests Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS software_centre_catalog (
    product_id UUID PRIMARY KEY REFERENCES software_products(product_id) ON DELETE CASCADE,
    category TEXT NOT NULL,
    description TEXT NOT NULL,
    internal_support_ref TEXT NULL,
    self_service_enabled BOOLEAN NOT NULL DEFAULT TRUE,
    licence_entitlement_limit INTEGER NULL,
    licence_entitlement_used INTEGER NOT NULL DEFAULT 0,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE TABLE IF NOT EXISTS software_centre_release_metadata (
    release_id UUID PRIMARY KEY REFERENCES software_releases(release_id) ON DELETE CASCADE,
    release_notes_plain TEXT NOT NULL DEFAULT '',
    is_historical_install_allowed BOOLEAN NOT NULL DEFAULT FALSE,
    is_prohibited BOOLEAN NOT NULL DEFAULT FALSE,
    prohibited_reason TEXT NULL,
    installer_type TEXT NOT NULL DEFAULT 'MSI',
    package_size_bytes BIGINT NOT NULL DEFAULT 0,
    reboot_allowed BOOLEAN NOT NULL DEFAULT FALSE,
    min_os_build INTEGER NULL,
    rollback_target_release_id UUID NULL REFERENCES software_releases(release_id) ON DELETE SET NULL,
    migration_notes TEXT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE TABLE IF NOT EXISTS software_release_dependencies (
    release_id UUID NOT NULL REFERENCES software_releases(release_id) ON DELETE CASCADE,
    depends_on_release_id UUID NOT NULL REFERENCES software_releases(release_id) ON DELETE CASCADE,
    sort_order INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (release_id, depends_on_release_id),
    CHECK (release_id <> depends_on_release_id)
);

CREATE INDEX IF NOT EXISTS ix_software_release_dependencies_dep
    ON software_release_dependencies (depends_on_release_id);

CREATE TABLE IF NOT EXISTS software_maintenance_windows (
    window_id UUID PRIMARY KEY,
    site_id TEXT NOT NULL,
    name TEXT NOT NULL,
    starts_at_utc TIMESTAMPTZ NOT NULL,
    ends_at_utc TIMESTAMPTZ NOT NULL,
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    created_by_sid TEXT NOT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_software_maintenance_windows_site_ends
    ON software_maintenance_windows (site_id, ends_at_utc DESC);

CREATE TABLE IF NOT EXISTS software_rollout_rings (
    ring_id UUID PRIMARY KEY,
    site_id TEXT NOT NULL,
    product_id UUID NOT NULL REFERENCES software_products(product_id) ON DELETE CASCADE,
    release_id UUID NOT NULL REFERENCES software_releases(release_id) ON DELETE CASCADE,
    stage TEXT NOT NULL,
    status TEXT NOT NULL,
    max_concurrent_installs INTEGER NOT NULL,
    max_bandwidth_kbps INTEGER NOT NULL,
    max_failure_percent DOUBLE PRECISION NOT NULL,
    active_count INTEGER NOT NULL DEFAULT 0,
    succeeded_count INTEGER NOT NULL DEFAULT 0,
    failed_count INTEGER NOT NULL DEFAULT 0,
    pause_reason TEXT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL,
    UNIQUE (site_id, product_id, release_id, stage)
);

CREATE TABLE IF NOT EXISTS software_centre_requests (
    request_id UUID PRIMARY KEY,
    site_id TEXT NOT NULL,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    product_id UUID NOT NULL REFERENCES software_products(product_id) ON DELETE CASCADE,
    release_id UUID NOT NULL REFERENCES software_releases(release_id) ON DELETE CASCADE,
    kind TEXT NOT NULL,
    state TEXT NOT NULL,
    requested_by_sid TEXT NOT NULL,
    idempotency_key TEXT NULL,
    maintenance_window_id UUID NULL REFERENCES software_maintenance_windows(window_id) ON DELETE SET NULL,
    deferred_until_utc TIMESTAMPTZ NULL,
    linked_deployment_job_id UUID NULL,
    linked_deployment_target_id UUID NULL,
    linked_support_ticket_id UUID NULL,
    rollback_from_release_id UUID NULL,
    migration_notes TEXT NULL,
    dependency_release_ids_json JSONB NOT NULL,
    reason_code TEXT NOT NULL,
    message TEXT NULL,
    approved_by_sid TEXT NULL,
    approved_at_utc TIMESTAMPTZ NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_software_centre_requests_idempotency
    ON software_centre_requests (requested_by_sid, device_id, release_id, idempotency_key)
    WHERE idempotency_key IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_software_centre_requests_site_updated
    ON software_centre_requests (site_id, updated_at_utc DESC);

CREATE TABLE IF NOT EXISTS software_centre_history (
    entry_id UUID PRIMARY KEY,
    request_id UUID NULL REFERENCES software_centre_requests(request_id) ON DELETE SET NULL,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    product_id UUID NOT NULL REFERENCES software_products(product_id) ON DELETE CASCADE,
    release_id UUID NOT NULL REFERENCES software_releases(release_id) ON DELETE CASCADE,
    action TEXT NOT NULL,
    state TEXT NOT NULL,
    actor_sid TEXT NOT NULL,
    reason_code TEXT NOT NULL,
    message TEXT NULL,
    occurred_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_software_centre_history_device_occurred
    ON software_centre_history (device_id, occurred_at_utc DESC);
