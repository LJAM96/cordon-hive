-- Cordon Hive Interactive Laboratory Floor Plans Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS lab_locations (
    location_id UUID PRIMARY KEY,
    site_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    parent_location_id UUID NULL REFERENCES lab_locations(location_id) ON DELETE RESTRICT,
    name TEXT NOT NULL,
    code TEXT NOT NULL,
    description TEXT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_lab_locations_site_code
    ON lab_locations (site_id, lower(code));

CREATE INDEX IF NOT EXISTS ix_lab_locations_site_parent
    ON lab_locations (site_id, parent_location_id);

CREATE TABLE IF NOT EXISTS floor_plans (
    floor_plan_id UUID PRIMARY KEY,
    site_id TEXT NOT NULL,
    location_id UUID NOT NULL REFERENCES lab_locations(location_id) ON DELETE RESTRICT,
    title TEXT NOT NULL,
    canvas_width INTEGER NOT NULL,
    canvas_height INTEGER NOT NULL,
    grid_size INTEGER NOT NULL,
    units_label TEXT NOT NULL,
    current_revision_number INTEGER NOT NULL DEFAULT 0,
    background_bytes BYTEA NULL,
    background_content_type TEXT NULL,
    background_width_px INTEGER NULL,
    background_height_px INTEGER NULL,
    background_sha256 TEXT NULL,
    row_version BIGINT NOT NULL DEFAULT 1,
    created_at_utc TIMESTAMPTZ NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_floor_plans_site_location
    ON floor_plans (site_id, location_id);

CREATE TABLE IF NOT EXISTS floor_plan_revisions (
    revision_id UUID PRIMARY KEY,
    floor_plan_id UUID NOT NULL REFERENCES floor_plans(floor_plan_id) ON DELETE CASCADE,
    revision_number INTEGER NOT NULL,
    change_summary TEXT NULL,
    created_by_user_sid TEXT NOT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    UNIQUE (floor_plan_id, revision_number)
);

CREATE INDEX IF NOT EXISTS ix_floor_plan_revisions_plan_rev_desc
    ON floor_plan_revisions (floor_plan_id, revision_number DESC);

CREATE TABLE IF NOT EXISTS asset_placements (
    placement_id UUID PRIMARY KEY,
    floor_plan_id UUID NOT NULL REFERENCES floor_plans(floor_plan_id) ON DELETE CASCADE,
    revision_number INTEGER NOT NULL,
    asset_id UUID NOT NULL REFERENCES assets(asset_id) ON DELETE CASCADE,
    linked_device_id UUID NULL,
    placement_label TEXT NULL,
    normalized_x DOUBLE PRECISION NOT NULL,
    normalized_y DOUBLE PRECISION NOT NULL,
    rotation_degrees DOUBLE PRECISION NOT NULL DEFAULT 0,
    is_alias BOOLEAN NOT NULL DEFAULT FALSE,
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    created_at_utc TIMESTAMPTZ NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_asset_placements_primary_active
    ON asset_placements (asset_id)
    WHERE is_active = TRUE AND is_alias = FALSE;

CREATE INDEX IF NOT EXISTS ix_asset_placements_plan_rev
    ON asset_placements (floor_plan_id, revision_number);

CREATE INDEX IF NOT EXISTS ix_asset_placements_plan_active
    ON asset_placements (floor_plan_id)
    WHERE is_active = TRUE;
