-- The per-order balance and threshold lookups filter refund requests by tenant, order and status: the Gateway's
-- pending list and decision queries, and the Agent Worker's refunded-or-reserved remainder. A plain index: migrations
-- run in a transaction, and the table is small.
CREATE INDEX IF NOT EXISTS ix_refund_requests_tenant_order_status ON refund_requests (tenant_id, order_id, status);
