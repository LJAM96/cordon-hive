-- Cordon Hive Hardware & Forensic Workload Benchmarking Schema (PostgreSQL)

CREATE TABLE IF NOT EXISTS benchmark_profiles (
    profile_id UUID PRIMARY KEY,
    name TEXT NOT NULL,
    profile_version TEXT NOT NULL,
    workload_kind TEXT NOT NULL,
    tool_version TEXT NOT NULL,
    synthetic_dataset_bytes BIGINT NOT NULL,
    dataset_sha256 TEXT NOT NULL,
    repeat_count INTEGER NOT NULL,
    max_temp_celsius DOUBLE PRECISION NOT NULL,
    min_free_space_bytes BIGINT NOT NULL,
    issued_utc TIMESTAMPTZ NOT NULL,
    expires_utc TIMESTAMPTZ NOT NULL,
    key_id TEXT NOT NULL,
    canonical_json TEXT NOT NULL,
    signature_base64 TEXT NOT NULL,
    algorithm TEXT NOT NULL,
    public_key_pem TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS benchmark_runs (
    run_id UUID PRIMARY KEY,
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    site_id TEXT NOT NULL,
    profile_id UUID NOT NULL REFERENCES benchmark_profiles(profile_id) ON DELETE RESTRICT,
    profile_version TEXT NOT NULL,
    workload_kind TEXT NOT NULL,
    dataset_sha256 TEXT NOT NULL,
    scratch_root_path TEXT NOT NULL,
    status TEXT NOT NULL,
    reason_code TEXT NOT NULL,
    is_valid_for_comparison BOOLEAN NOT NULL DEFAULT FALSE,
    scratch_cleaned BOOLEAN NOT NULL DEFAULT FALSE,
    median_value DOUBLE PRECISION NULL,
    variance_value DOUBLE PRECISION NULL,
    units TEXT NOT NULL,
    environment_summary TEXT NULL,
    power_plan TEXT NULL,
    peak_temp_celsius DOUBLE PRECISION NULL,
    requested_by_sid TEXT NOT NULL,
    samples_json JSONB NOT NULL,
    started_at_utc TIMESTAMPTZ NOT NULL,
    completed_at_utc TIMESTAMPTZ NULL
);

CREATE INDEX IF NOT EXISTS ix_benchmark_runs_device_started
    ON benchmark_runs (device_id, started_at_utc DESC);
