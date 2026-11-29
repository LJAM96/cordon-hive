-- Cordon Hive Advanced Forensic Software Validation / Quality Assurance Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS qa_config_profiles (
    profile_id UUID PRIMARY KEY,
    product_id UUID NOT NULL REFERENCES software_products(product_id) ON DELETE CASCADE,
    name TEXT NOT NULL,
    allowlisted_settings_json JSONB NOT NULL,
    canonical_sha256 TEXT NOT NULL,
    created_by_sid TEXT NOT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_qa_config_profiles_product
    ON qa_config_profiles (product_id, created_at_utc DESC);

CREATE TABLE IF NOT EXISTS qa_validation_records (
    validation_record_id UUID PRIMARY KEY,
    product_id UUID NOT NULL REFERENCES software_products(product_id) ON DELETE CASCADE,
    release_id UUID NOT NULL REFERENCES software_releases(release_id) ON DELETE CASCADE,
    revision_number INTEGER NOT NULL,
    supersedes_record_id UUID NULL REFERENCES qa_validation_records(validation_record_id) ON DELETE SET NULL,
    modules_json JSONB NOT NULL,
    intended_use TEXT NOT NULL,
    validation_scope TEXT NOT NULL,
    tested_os_build INTEGER NULL,
    config_profile_id UUID NULL REFERENCES qa_config_profiles(profile_id) ON DELETE SET NULL,
    report_reference TEXT NULL,
    report_sha256 TEXT NULL,
    method_limitations TEXT NOT NULL,
    status TEXT NOT NULL,
    submitted_by_sid TEXT NOT NULL,
    approved_by_sid TEXT NULL,
    effective_from_utc TIMESTAMPTZ NOT NULL,
    review_due_utc TIMESTAMPTZ NOT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL,
    approved_at_utc TIMESTAMPTZ NULL,
    revoked_at_utc TIMESTAMPTZ NULL,
    revoked_reason TEXT NULL,
    UNIQUE (product_id, release_id, revision_number)
);

CREATE INDEX IF NOT EXISTS ix_qa_validation_records_release_rev
    ON qa_validation_records (release_id, revision_number DESC);

CREATE TABLE IF NOT EXISTS qa_validation_exceptions (
    exception_id UUID PRIMARY KEY,
    site_id TEXT NOT NULL,
    device_id UUID NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    product_id UUID NOT NULL REFERENCES software_products(product_id) ON DELETE CASCADE,
    release_id UUID NOT NULL REFERENCES software_releases(release_id) ON DELETE CASCADE,
    reason TEXT NOT NULL,
    requested_by_sid TEXT NOT NULL,
    approved_by_sid TEXT NOT NULL,
    starts_at_utc TIMESTAMPTZ NOT NULL,
    expires_at_utc TIMESTAMPTZ NOT NULL,
    revoked_at_utc TIMESTAMPTZ NULL,
    revoked_reason TEXT NULL
);

CREATE INDEX IF NOT EXISTS ix_qa_validation_exceptions_product_release
    ON qa_validation_exceptions (product_id, release_id, expires_at_utc DESC);

CREATE TABLE IF NOT EXISTS qa_module_observations (
    observation_id UUID PRIMARY KEY,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    product_id UUID NOT NULL REFERENCES software_products(product_id) ON DELETE CASCADE,
    release_id UUID NULL REFERENCES software_releases(release_id) ON DELETE SET NULL,
    modules_json JSONB NOT NULL,
    observed_config_sha256 TEXT NULL,
    observed_os_build INTEGER NULL,
    observed_at_utc TIMESTAMPTZ NOT NULL,
    recorded_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_qa_module_observations_device_product_observed
    ON qa_module_observations (device_id, product_id, observed_at_utc DESC);
