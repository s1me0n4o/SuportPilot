-- The sample marketplace's shared, persistent refund state. The frozen records (users, orders, payments, disputes) stay
-- in the embedded seed; these tables hold what changed since. The ledger: one row per refunded payment, with the amount
-- refunded since the seed.
CREATE TABLE IF NOT EXISTS marketplace_payment_refunds (
    tenant_id       text          NOT NULL,
    payment_id      text          NOT NULL,
    refunded_amount numeric(12,2) NOT NULL CHECK (refunded_amount > 0),
    updated_at      timestamptz   NOT NULL,
    PRIMARY KEY (tenant_id, payment_id)
);

-- The durable idempotency records of the refund writer, written in the same transaction as the ledger rows.
CREATE TABLE IF NOT EXISTS marketplace_refund_records (
    tenant_id       text          NOT NULL,
    idempotency_key text          NOT NULL,
    order_id        text          NOT NULL,
    requester_id    text          NOT NULL,
    payment_ids     text[]        NOT NULL,
    amount          numeric(12,2) NOT NULL CHECK (amount > 0),
    currency        text          NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
    kind            text          NOT NULL CHECK (kind IN ('HeldFunds', 'Clawback')),
    recorded_at     timestamptz   NOT NULL,
    PRIMARY KEY (tenant_id, idempotency_key)
);

-- One row: the backend-wide highest fencing token seen (null until the first token), and the row lock that serializes
-- every refund.
CREATE TABLE IF NOT EXISTS marketplace_refund_fencing (
    id            smallint PRIMARY KEY CHECK (id = 1),
    highest_token bigint   NULL CHECK (highest_token > 0)
);
INSERT INTO marketplace_refund_fencing (id, highest_token) VALUES (1, NULL) ON CONFLICT (id) DO NOTHING;

-- The McpServer's read access: SELECT on the ledger only (no tickets, refund requests, records or fencing). Roles are
-- cluster-wide, so the migrator needs CREATEROLE (the compose dev user is a superuser). A login role for the McpServer
-- is created outside the migrations: CREATE ROLE <login> LOGIN PASSWORD '...' IN ROLE supportpilot_marketplace_reader;
-- Two databases or schemas migrating at once may both try to create the role: the loser's error is ignored.
DO $$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'supportpilot_marketplace_reader') THEN
        CREATE ROLE supportpilot_marketplace_reader NOLOGIN;
    END IF;
EXCEPTION
    WHEN duplicate_object OR unique_violation THEN NULL;
END
$$;
GRANT SELECT ON marketplace_payment_refunds TO supportpilot_marketplace_reader;

-- Schema rights: USAGE so the reader can resolve the ledger, and never CREATE. Both cover public and the schema the
-- migrations run in (the first schema of the search_path; public in production). A role-level REVOKE cannot undo a
-- grant to PUBLIC: PostgreSQL 15 and later give PUBLIC no CREATE on public, but 14 and older do, and there only
-- REVOKE CREATE ON SCHEMA public FROM PUBLIC (README, role setup) stops the reader. The migration leaves that to the
-- operator, because other roles of the database may rely on it. GRANT and REVOKE repeat safely.
GRANT USAGE ON SCHEMA public TO supportpilot_marketplace_reader;
REVOKE CREATE ON SCHEMA public FROM supportpilot_marketplace_reader;
DO $$
BEGIN
    EXECUTE format('GRANT USAGE ON SCHEMA %I TO supportpilot_marketplace_reader', current_schema());
    EXECUTE format('REVOKE CREATE ON SCHEMA %I FROM supportpilot_marketplace_reader', current_schema());
END
$$;
