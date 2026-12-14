-- Portable tools (e.g. X-Ways Forensics) are a folder copied to the PC rather than an installer: where it goes,
-- which program the shortcut starts, and the shortcut's name.
ALTER TABLE software_release_install_options
    ADD COLUMN IF NOT EXISTS portable_install_dir TEXT NULL,
    ADD COLUMN IF NOT EXISTS portable_launch_exe TEXT NULL,
    ADD COLUMN IF NOT EXISTS portable_shortcut_name TEXT NULL;
