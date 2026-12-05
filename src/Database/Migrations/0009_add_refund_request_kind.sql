-- What a refund request takes back: 'refund' (held funds) or 'clawback' (payments already released to the
-- freelancer, while a dispute is open). The default backfills every existing row as 'refund'; it is then dropped, so
-- every new insert must state the kind.
ALTER TABLE refund_requests ADD COLUMN IF NOT EXISTS kind text NOT NULL DEFAULT 'refund';
ALTER TABLE refund_requests ALTER COLUMN kind DROP DEFAULT;

ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_kind_check;
ALTER TABLE refund_requests ADD CONSTRAINT refund_requests_kind_check
    CHECK (kind IN ('refund', 'clawback'));
