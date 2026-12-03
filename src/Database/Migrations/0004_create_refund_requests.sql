CREATE TABLE IF NOT EXISTS refund_requests (
    id           uuid          PRIMARY KEY,
    tenant_id    text          NOT NULL,
    ticket_id    uuid          NOT NULL REFERENCES tickets (id),
    requester_id text          NOT NULL,
    order_id     text          NOT NULL,
    payment_ids  text[]        NOT NULL,
    amount       numeric(12,2) NOT NULL CHECK (amount > 0),
    currency     text          NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
    reason       text          NOT NULL,
    status       text          NOT NULL CHECK (status IN ('Pending', 'Approved', 'Rejected')),
    created_at   timestamptz   NOT NULL,
    decided_at   timestamptz   NULL,
    decided_by   text          NULL,
    CHECK ((status = 'Pending' AND decided_at IS NULL AND decided_by IS NULL)
        OR (status <> 'Pending' AND decided_at IS NOT NULL AND decided_by IS NOT NULL))
);
CREATE INDEX IF NOT EXISTS ix_refund_requests_tenant_status ON refund_requests (tenant_id, status, created_at);
CREATE UNIQUE INDEX IF NOT EXISTS ux_refund_requests_pending_order ON refund_requests (tenant_id, order_id) WHERE status = 'Pending';
