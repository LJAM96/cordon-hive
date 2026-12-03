-- Cordon Hive per-tool update policy (PostgreSQL).
-- NotifyOnly: users of PCs running an older version are told a new version is available in Software Centre.
-- ForceUpdate: PCs running an older version have the approved, signed release installed automatically (no restarts).

CREATE TABLE IF NOT EXISTS software_update_policies (
    product_id UUID PRIMARY KEY REFERENCES software_products(product_id) ON DELETE CASCADE,
    policy TEXT NOT NULL DEFAULT 'NotifyOnly',
    updated_by_sid TEXT NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

-- One row per (release, device) once that release has been queued or notified for that device, so neither
-- happens twice (e.g. a failed forced install is not retried endlessly; an administrator can see it instead).
CREATE TABLE IF NOT EXISTS software_update_actions (
    release_id UUID NOT NULL,
    device_id UUID NOT NULL,
    action TEXT NOT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (release_id, device_id)
);
