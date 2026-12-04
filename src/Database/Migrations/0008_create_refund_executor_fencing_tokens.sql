-- Fencing tokens for the refund executor lease: a Gateway takes the next value each time it takes the lease, while it
-- holds the advisory lock, so a later holder's token is always greater than any earlier holder's.
CREATE SEQUENCE IF NOT EXISTS refund_executor_fencing_tokens AS bigint START WITH 1 INCREMENT BY 1 NO CYCLE;
