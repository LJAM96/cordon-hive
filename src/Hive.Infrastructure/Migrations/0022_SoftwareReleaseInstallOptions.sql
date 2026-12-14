-- Cordon Hive release install options (PostgreSQL).
-- How the agent runs a release's installer: the installer family (MSI, Inno Setup, WiX Burn, NSIS, custom), its
-- silent switches, and any side files (e.g. split .7z/.bin payloads) that must sit next to the main installer.

CREATE TABLE IF NOT EXISTS software_release_install_options (
    release_id UUID PRIMARY KEY REFERENCES software_releases(release_id) ON DELETE CASCADE,
    installer_family TEXT NOT NULL,
    silent_args TEXT NOT NULL,
    additional_package_ids UUID[] NOT NULL DEFAULT '{}',
    -- Programs (image names) that must be closed before the installer runs; the agent waits while any is open.
    protected_processes TEXT[] NOT NULL DEFAULT '{}',
    updated_at_utc TIMESTAMPTZ NOT NULL
);
