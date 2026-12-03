-- Cordon Hive device identity: admin aliases, automatic assignment from sign-in history, and a directory cache of
-- Windows account / display names (PostgreSQL).

CREATE TABLE IF NOT EXISTS device_profiles (
    device_id UUID PRIMARY KEY REFERENCES devices(device_id) ON DELETE CASCADE,
    alias TEXT NULL,
    assignment_mode TEXT NOT NULL DEFAULT 'Automatic',
    updated_by_sid TEXT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);

-- Assignments made by an administrator before automatic assignment existed are kept as manual.
INSERT INTO device_profiles (device_id, alias, assignment_mode, updated_by_sid, updated_at_utc)
SELECT device_id, NULL, 'Manual', 'migration', NOW()
FROM devices
WHERE assigned_user_sid IS NOT NULL
ON CONFLICT (device_id) DO NOTHING;

-- One row per Windows logon session observed on a device (logon time identifies the session).
CREATE TABLE IF NOT EXISTS device_sign_ins (
    device_id UUID NOT NULL REFERENCES devices(device_id) ON DELETE CASCADE,
    user_sid TEXT NOT NULL,
    logon_at_utc TIMESTAMPTZ NOT NULL,
    last_observed_at_utc TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (device_id, user_sid, logon_at_utc)
);

CREATE INDEX IF NOT EXISTS ix_device_sign_ins_device_logon
    ON device_sign_ins (device_id, logon_at_utc DESC);

CREATE TABLE IF NOT EXISTS directory_users (
    user_sid TEXT PRIMARY KEY,
    account_name TEXT NULL,
    display_name TEXT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);
