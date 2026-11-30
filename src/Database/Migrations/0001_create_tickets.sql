CREATE TABLE IF NOT EXISTS tickets (
    id           uuid        PRIMARY KEY,
    tenant_id    text        NOT NULL,
    requester_id text        NOT NULL,
    subject      text        NOT NULL,
    body         text        NOT NULL,
    status       text        NOT NULL,
    created_at   timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_tickets_tenant_id ON tickets (tenant_id);
