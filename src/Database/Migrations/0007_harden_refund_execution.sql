-- Execution attempts: counted when claimed (before the backend call), backed off with next_attempt_at (null = due now).
ALTER TABLE refund_requests
    ADD COLUMN IF NOT EXISTS attempt_count   integer     NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS last_attempt_at timestamptz NULL,
    ADD COLUMN IF NOT EXISTS next_attempt_at timestamptz NULL;

ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_attempt_count_check;
ALTER TABLE refund_requests ADD CONSTRAINT refund_requests_attempt_count_check
    CHECK (attempt_count >= 0);

-- After MaxAttempts attempts without a recorded result the executor gives up: the request becomes DeadLettered.
ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_status_check;
ALTER TABLE refund_requests ADD CONSTRAINT refund_requests_status_check
    CHECK (status IN ('Pending', 'Approved', 'Rejected', 'Executed', 'Failed', 'DeadLettered'));

-- executed_at is when the executor recorded a final outcome, whatever it is.
ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_execution_check;
ALTER TABLE refund_requests ADD CONSTRAINT refund_requests_execution_check
    CHECK ((status IN ('Executed', 'Failed', 'DeadLettered')) = (executed_at IS NOT NULL));

-- The executor's queue: due Approved requests, never-attempted first, then the least recently attempted.
DROP INDEX IF EXISTS ix_refund_requests_approved;
CREATE INDEX IF NOT EXISTS ix_refund_requests_execution_queue
    ON refund_requests (last_attempt_at NULLS FIRST, decided_at, id) WHERE status = 'Approved';

-- One row per recorded execution outcome, written in the same transaction as the request's status change.
CREATE TABLE IF NOT EXISTS refund_executions (
    id                uuid          PRIMARY KEY,
    tenant_id         text          NOT NULL,
    refund_request_id uuid          NOT NULL REFERENCES refund_requests (id),
    actor             text          NOT NULL CHECK (actor = 'executor'),
    attempt           integer       NOT NULL CHECK (attempt >= 1),
    recorded_at       timestamptz   NOT NULL,
    outcome           text          NOT NULL CHECK (outcome IN ('Executed', 'Failed', 'DeadLettered')),
    backend_result    text          NULL CHECK (backend_result IN ('refunded', 'replayed', 'refused')),
    failure_code      text          NULL,
    amount            numeric(12,2) NOT NULL,
    currency          text          NOT NULL,
    CONSTRAINT refund_executions_result_check CHECK (
        (outcome = 'Executed' AND backend_result IS NOT NULL AND backend_result IN ('refunded', 'replayed')
            AND failure_code IS NULL)
        OR (outcome = 'Failed' AND backend_result IS NOT NULL AND backend_result = 'refused'
            AND failure_code IS NOT NULL AND failure_code IN (
                'invalid_request', 'order_not_found', 'not_client', 'order_not_refundable',
                'payment_not_refundable', 'amount_mismatch', 'currency_mismatch', 'idempotency_conflict'))
        OR (outcome = 'DeadLettered' AND backend_result IS NULL AND failure_code IS NULL))
);
CREATE INDEX IF NOT EXISTS ix_refund_executions_request ON refund_executions (refund_request_id, recorded_at);

-- Append-only: every UPDATE, DELETE and TRUNCATE on refund_executions raises an error.
CREATE OR REPLACE FUNCTION refund_executions_append_only() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'refund_executions is append-only: % is not allowed', TG_OP
        USING ERRCODE = 'insufficient_privilege';
END;
$$;
DROP TRIGGER IF EXISTS refund_executions_no_update_delete ON refund_executions;
CREATE TRIGGER refund_executions_no_update_delete
    BEFORE UPDATE OR DELETE ON refund_executions
    FOR EACH ROW EXECUTE FUNCTION refund_executions_append_only();
DROP TRIGGER IF EXISTS refund_executions_no_truncate ON refund_executions;
CREATE TRIGGER refund_executions_no_truncate
    BEFORE TRUNCATE ON refund_executions
    FOR EACH STATEMENT EXECUTE FUNCTION refund_executions_append_only();
