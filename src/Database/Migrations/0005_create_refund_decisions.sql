CREATE TABLE IF NOT EXISTS refund_decisions (
    id                uuid          PRIMARY KEY,
    tenant_id         text          NOT NULL,
    refund_request_id uuid          NOT NULL REFERENCES refund_requests (id),
    action            text          NOT NULL CHECK (action IN ('Approve', 'Reject')),
    approver          text          NOT NULL,
    key_name          text          NOT NULL,
    decided_at        timestamptz   NOT NULL,
    amount            numeric(12,2) NOT NULL,
    currency          text          NOT NULL,
    resulting_status  text          NOT NULL CHECK (resulting_status IN ('Pending', 'Approved', 'Rejected'))
);
CREATE INDEX IF NOT EXISTS ix_refund_decisions_request ON refund_decisions (refund_request_id, decided_at);

-- Append-only: every UPDATE, DELETE and TRUNCATE on refund_decisions raises an error.
CREATE OR REPLACE FUNCTION refund_decisions_append_only() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'refund_decisions is append-only: % is not allowed', TG_OP
        USING ERRCODE = 'insufficient_privilege';
END;
$$;
DROP TRIGGER IF EXISTS refund_decisions_no_update_delete ON refund_decisions;
CREATE TRIGGER refund_decisions_no_update_delete
    BEFORE UPDATE OR DELETE ON refund_decisions
    FOR EACH ROW EXECUTE FUNCTION refund_decisions_append_only();
DROP TRIGGER IF EXISTS refund_decisions_no_truncate ON refund_decisions;
CREATE TRIGGER refund_decisions_no_truncate
    BEFORE TRUNCATE ON refund_decisions
    FOR EACH STATEMENT EXECUTE FUNCTION refund_decisions_append_only();
