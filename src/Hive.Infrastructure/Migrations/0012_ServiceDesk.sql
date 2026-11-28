-- Cordon Hive Service Desk Schema (PostgreSQL)

CREATE SEQUENCE IF NOT EXISTS support_ticket_number_seq START 1;

CREATE TABLE IF NOT EXISTS support_tickets (
    ticket_id UUID PRIMARY KEY,
    ticket_number TEXT NOT NULL,
    site_id TEXT NOT NULL,
    ticket_type TEXT NOT NULL,
    severity TEXT NOT NULL,
    status TEXT NOT NULL,
    approval_state TEXT NOT NULL,
    title TEXT NOT NULL,
    description TEXT NOT NULL,
    reporter_user_sid TEXT NOT NULL,
    reporter_display_name TEXT NOT NULL,
    assigned_to_user_sid TEXT NULL,
    approved_by_user_sid TEXT NULL,
    approved_at_utc TIMESTAMPTZ NULL,
    asset_id UUID NULL REFERENCES assets(asset_id) ON DELETE SET NULL,
    device_id UUID NULL REFERENCES devices(device_id) ON DELETE SET NULL,
    requested_asset_category TEXT NULL,
    requested_quantity INTEGER NOT NULL DEFAULT 0,
    fulfilled_quantity INTEGER NOT NULL DEFAULT 0,
    diagnostic_bundle_json JSONB NULL,
    resolution_summary TEXT NULL,
    client_draft_id TEXT NULL,
    row_version BIGINT NOT NULL DEFAULT 1,
    created_at_utc TIMESTAMPTZ NOT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL,
    resolved_at_utc TIMESTAMPTZ NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_support_tickets_ticket_number
    ON support_tickets (lower(ticket_number));

CREATE UNIQUE INDEX IF NOT EXISTS ux_support_tickets_client_draft
    ON support_tickets (site_id, reporter_user_sid, client_draft_id)
    WHERE client_draft_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_support_tickets_site_status
    ON support_tickets (site_id, status, ticket_type);

CREATE INDEX IF NOT EXISTS ix_support_tickets_reporter
    ON support_tickets (reporter_user_sid, created_at_utc DESC);

CREATE TABLE IF NOT EXISTS support_ticket_comments (
    comment_id UUID PRIMARY KEY,
    ticket_id UUID NOT NULL REFERENCES support_tickets(ticket_id) ON DELETE CASCADE,
    author_user_sid TEXT NOT NULL,
    author_display_name TEXT NOT NULL,
    body TEXT NOT NULL,
    is_internal_note BOOLEAN NOT NULL DEFAULT FALSE,
    created_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_support_ticket_comments_ticket_created
    ON support_ticket_comments (ticket_id, created_at_utc ASC);

CREATE TABLE IF NOT EXISTS support_ticket_events (
    event_id UUID PRIMARY KEY,
    ticket_id UUID NOT NULL REFERENCES support_tickets(ticket_id) ON DELETE CASCADE,
    actor_user_sid TEXT NOT NULL,
    event_type TEXT NOT NULL,
    from_status TEXT NULL,
    to_status TEXT NULL,
    detail TEXT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_support_ticket_events_ticket_created
    ON support_ticket_events (ticket_id, created_at_utc ASC);

CREATE TABLE IF NOT EXISTS support_ticket_attachments (
    attachment_id UUID PRIMARY KEY,
    ticket_id UUID NOT NULL REFERENCES support_tickets(ticket_id) ON DELETE CASCADE,
    file_name TEXT NOT NULL,
    content_type TEXT NOT NULL,
    byte_length BIGINT NOT NULL,
    sha256_hex TEXT NOT NULL,
    quarantine_status TEXT NOT NULL,
    scanner_engine TEXT NULL,
    payload_bytes BYTEA NOT NULL,
    uploaded_at_utc TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_support_ticket_attachments_ticket_uploaded
    ON support_ticket_attachments (ticket_id, uploaded_at_utc ASC);
