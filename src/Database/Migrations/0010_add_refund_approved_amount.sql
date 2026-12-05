-- Partial approvals: amount stays the proposed amount; approved_amount is what the approval pays out
-- (0 < approved_amount <= amount). It is set exactly when the request was approved.
ALTER TABLE refund_requests ADD COLUMN IF NOT EXISTS approved_amount numeric(12,2) NULL;

-- Every request approved before partial approvals existed was approved for its full amount.
UPDATE refund_requests SET approved_amount = amount
    WHERE status IN ('Approved', 'Executed', 'Failed', 'DeadLettered') AND approved_amount IS NULL;

ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_approved_amount_check;
ALTER TABLE refund_requests ADD CONSTRAINT refund_requests_approved_amount_check
    CHECK (approved_amount IS NULL OR (approved_amount > 0 AND approved_amount <= amount));

ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_approved_amount_status_check;
ALTER TABLE refund_requests ADD CONSTRAINT refund_requests_approved_amount_status_check
    CHECK ((status IN ('Approved', 'Executed', 'Failed', 'DeadLettered')) = (approved_amount IS NOT NULL));

-- Each Approve decision records the amount it approved; amount stays the proposed amount. refund_decisions is
-- append-only, so existing rows are not backfilled: an Approve row with a NULL approved_amount is a legacy full
-- approval and is read as amount.
ALTER TABLE refund_decisions ADD COLUMN IF NOT EXISTS approved_amount numeric(12,2) NULL;

ALTER TABLE refund_decisions DROP CONSTRAINT IF EXISTS refund_decisions_approved_amount_check;
ALTER TABLE refund_decisions ADD CONSTRAINT refund_decisions_approved_amount_check
    CHECK (approved_amount IS NULL OR (action = 'Approve' AND approved_amount > 0 AND approved_amount <= amount));

-- New Approve rows must carry the amount (NOT VALID: the legacy rows are not checked).
ALTER TABLE refund_decisions DROP CONSTRAINT IF EXISTS refund_decisions_approve_amount_required;
ALTER TABLE refund_decisions ADD CONSTRAINT refund_decisions_approve_amount_required
    CHECK ((action = 'Approve') = (approved_amount IS NOT NULL)) NOT VALID;
