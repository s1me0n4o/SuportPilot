ALTER TABLE refund_requests
    ADD COLUMN IF NOT EXISTS executed_at    timestamptz NULL,
    ADD COLUMN IF NOT EXISTS failure_reason text        NULL;

-- An Approved request is executed once: it becomes Executed or Failed.
ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_status_check;
ALTER TABLE refund_requests ADD CONSTRAINT refund_requests_status_check
    CHECK (status IN ('Pending', 'Approved', 'Rejected', 'Executed', 'Failed'));

-- executed_at is set exactly when the request was executed, whatever the outcome.
ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_execution_check;
ALTER TABLE refund_requests ADD CONSTRAINT refund_requests_execution_check
    CHECK ((status IN ('Executed', 'Failed')) = (executed_at IS NOT NULL));

-- failure_reason is set exactly on Failed requests, and is one of the backend's refusal codes.
ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_failure_check;
ALTER TABLE refund_requests ADD CONSTRAINT refund_requests_failure_check
    CHECK ((status = 'Failed') = (failure_reason IS NOT NULL)
        AND (failure_reason IS NULL OR failure_reason IN (
            'invalid_request', 'order_not_found', 'not_client', 'order_not_refundable',
            'payment_not_refundable', 'amount_mismatch', 'currency_mismatch', 'idempotency_conflict')));

-- The executor's queue: Approved requests, oldest decision first.
CREATE INDEX IF NOT EXISTS ix_refund_requests_approved ON refund_requests (decided_at, id) WHERE status = 'Approved';
