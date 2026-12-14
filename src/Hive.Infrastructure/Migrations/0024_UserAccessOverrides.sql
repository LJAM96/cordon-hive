-- Hive access chosen by an administrator on the Users page, per Windows account. It wins over the AD group mapping
-- at every sign-in: 'Administrator' or 'User' (a normal examiner). No row = decided by AD groups.
CREATE TABLE IF NOT EXISTS user_access_overrides (
    user_sid TEXT PRIMARY KEY,
    access_level TEXT NOT NULL CHECK (access_level IN ('Administrator', 'User')),
    account_name TEXT NULL,
    display_name TEXT NULL,
    updated_by_sid TEXT NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL
);
