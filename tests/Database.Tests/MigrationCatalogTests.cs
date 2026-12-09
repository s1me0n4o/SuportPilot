namespace SupportPilot.Database.Tests;

public class MigrationCatalogTests
{
    // The DDL PostgresTicketStore ran at runtime in job 004, copied verbatim.
    private const string Job004SchemaSql = """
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
        """;

    [Fact]
    public void Embedded_FirstMigrationCreatesTicketsIdempotently()
    {
        var first = MigrationCatalog.Embedded[0];

        Assert.Equal(1, first.Version);
        Assert.Equal("create_tickets", first.Name);
        Assert.Equal(Normalize(Job004SchemaSql), Normalize(first.Sql));
        Assert.Contains("CREATE TABLE IF NOT EXISTS tickets", first.Sql);
        Assert.Contains("CREATE INDEX IF NOT EXISTS ix_tickets_tenant_id", first.Sql);
    }

    [Fact]
    public void Embedded_IsAValidCatalog()
    {
        var embedded = MigrationCatalog.Embedded;

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13], embedded.Select(migration => migration.Version));
    }

    [Fact]
    public void Embedded_SecondMigrationAddsAnswerColumns()
    {
        var second = MigrationCatalog.Embedded[1];

        Assert.Equal(2, second.Version);
        Assert.Equal("add_ticket_answer", second.Name);
        Assert.Equal(
            Normalize("""
                ALTER TABLE tickets ADD COLUMN IF NOT EXISTS answer text NULL;
                ALTER TABLE tickets ADD COLUMN IF NOT EXISTS answered_at timestamptz NULL;
                """),
            Normalize(second.Sql));
    }

    [Fact]
    public void Embedded_ThirdMigrationCreatesPolicyChunks()
    {
        var third = MigrationCatalog.Embedded[2];

        Assert.Equal(3, third.Version);
        Assert.Equal("create_policy_chunks", third.Name);
        Assert.Contains("CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;", third.Sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS policy_chunks", third.Sql);
        Assert.Contains("embedding       public.vector(1024) NOT NULL", third.Sql);
        Assert.Contains("PRIMARY KEY (tenant_id, document_id, chunk_index)", third.Sql);
        Assert.Equal(
            Normalize("""
                CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;
                CREATE TABLE IF NOT EXISTS policy_chunks (
                    tenant_id       text         NOT NULL,
                    document_id     text         NOT NULL,
                    chunk_index     integer      NOT NULL,
                    title           text         NOT NULL,
                    section         text         NOT NULL,
                    source_path     text         NOT NULL,
                    content         text         NOT NULL,
                    embedding       public.vector(1024) NOT NULL,
                    embedding_model text         NOT NULL,
                    ingested_at     timestamptz  NOT NULL,
                    PRIMARY KEY (tenant_id, document_id, chunk_index)
                );
                """),
            Normalize(third.Sql));
    }

    [Fact]
    public void Embedded_FourthMigrationCreatesRefundRequests()
    {
        var fourth = MigrationCatalog.Embedded[3];

        Assert.Equal(4, fourth.Version);
        Assert.Equal("create_refund_requests", fourth.Name);
        Assert.Equal(
            Normalize("""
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
                """),
            Normalize(fourth.Sql));
    }

    [Fact]
    public void Embedded_FifthMigrationCreatesAppendOnlyRefundDecisions()
    {
        var fifth = MigrationCatalog.Embedded[4];

        Assert.Equal(5, fifth.Version);
        Assert.Equal("create_refund_decisions", fifth.Name);
        Assert.Contains("CREATE TABLE IF NOT EXISTS refund_decisions (", fifth.Sql);
        Assert.Contains("refund_request_id uuid          NOT NULL REFERENCES refund_requests (id)", fifth.Sql);
        Assert.Contains("action            text          NOT NULL CHECK (action IN ('Approve', 'Reject'))", fifth.Sql);
        Assert.Contains("resulting_status  text          NOT NULL CHECK (resulting_status IN ('Pending', 'Approved', 'Rejected'))", fifth.Sql);
        Assert.Contains("CREATE INDEX IF NOT EXISTS ix_refund_decisions_request ON refund_decisions (refund_request_id, decided_at);", fifth.Sql);

        // Idempotent and unqualified, so it reruns safely and follows the connection's search_path.
        Assert.Contains("CREATE OR REPLACE FUNCTION refund_decisions_append_only()", fifth.Sql);
        Assert.Contains("DROP TRIGGER IF EXISTS refund_decisions_no_update_delete ON refund_decisions;", fifth.Sql);
        Assert.Contains("BEFORE UPDATE OR DELETE ON refund_decisions", fifth.Sql);
        Assert.Contains("FOR EACH ROW EXECUTE FUNCTION refund_decisions_append_only();", fifth.Sql);
        Assert.Contains("DROP TRIGGER IF EXISTS refund_decisions_no_truncate ON refund_decisions;", fifth.Sql);
        Assert.Contains("BEFORE TRUNCATE ON refund_decisions", fifth.Sql);
        Assert.Contains("FOR EACH STATEMENT EXECUTE FUNCTION refund_decisions_append_only();", fifth.Sql);
        Assert.DoesNotContain("public.", fifth.Sql);
        Assert.Equal(2, fifth.Sql.Split("CREATE TRIGGER ").Length - 1);
        Assert.Equal(2, fifth.Sql.Split("DROP TRIGGER IF EXISTS ").Length - 1);
    }

    [Fact]
    public void Embedded_SixthMigrationAddsRefundExecution()
    {
        var sixth = MigrationCatalog.Embedded[5];

        Assert.Equal(6, sixth.Version);
        Assert.Equal("add_refund_execution", sixth.Name);
        Assert.Contains("ADD COLUMN IF NOT EXISTS executed_at    timestamptz NULL", sixth.Sql);
        Assert.Contains("ADD COLUMN IF NOT EXISTS failure_reason text        NULL", sixth.Sql);
        Assert.Contains("CHECK (status IN ('Pending', 'Approved', 'Rejected', 'Executed', 'Failed'))", sixth.Sql);
        Assert.Contains("CHECK ((status IN ('Executed', 'Failed')) = (executed_at IS NOT NULL))", sixth.Sql);
        Assert.Contains("CHECK ((status = 'Failed') = (failure_reason IS NOT NULL)", sixth.Sql);
        foreach (var code in new[]
        {
            "invalid_request", "order_not_found", "not_client", "order_not_refundable",
            "payment_not_refundable", "amount_mismatch", "currency_mismatch", "idempotency_conflict",
        })
        {
            Assert.Contains($"'{code}'", sixth.Sql);
        }

        Assert.Contains(
            "CREATE INDEX IF NOT EXISTS ix_refund_requests_approved ON refund_requests (decided_at, id) WHERE status = 'Approved';",
            sixth.Sql);

        // Safe to re-run: every constraint is dropped before it is added again.
        foreach (var constraint in new[] { "refund_requests_status_check", "refund_requests_execution_check", "refund_requests_failure_check" })
        {
            Assert.Contains($"DROP CONSTRAINT IF EXISTS {constraint};", sixth.Sql);
            Assert.Contains($"ADD CONSTRAINT {constraint}", sixth.Sql);
        }

        Assert.DoesNotContain("public.", sixth.Sql);
    }

    [Fact]
    public void Embedded_SeventhMigrationHardensRefundExecution()
    {
        var seventh = MigrationCatalog.Embedded[6];

        Assert.Equal(7, seventh.Version);
        Assert.Equal("harden_refund_execution", seventh.Name);
        Assert.Contains("ADD COLUMN IF NOT EXISTS attempt_count   integer     NOT NULL DEFAULT 0", seventh.Sql);
        Assert.Contains("ADD COLUMN IF NOT EXISTS last_attempt_at timestamptz NULL", seventh.Sql);
        Assert.Contains("ADD COLUMN IF NOT EXISTS next_attempt_at timestamptz NULL", seventh.Sql);
        Assert.Contains("CHECK (attempt_count >= 0)", seventh.Sql);
        Assert.Contains("CHECK (status IN ('Pending', 'Approved', 'Rejected', 'Executed', 'Failed', 'DeadLettered'))", seventh.Sql);
        Assert.Contains("CHECK ((status IN ('Executed', 'Failed', 'DeadLettered')) = (executed_at IS NOT NULL))", seventh.Sql);

        // The 0006 failure check is unchanged: a DeadLettered request keeps a null failure_reason.
        Assert.DoesNotContain("refund_requests_failure_check", seventh.Sql);

        Assert.Contains("DROP INDEX IF EXISTS ix_refund_requests_approved;", seventh.Sql);
        Assert.Contains(
            "ON refund_requests (last_attempt_at NULLS FIRST, decided_at, id) WHERE status = 'Approved';", seventh.Sql);

        // Safe to re-run: every constraint is dropped before it is added again.
        foreach (var constraint in new[] { "refund_requests_attempt_count_check", "refund_requests_status_check", "refund_requests_execution_check" })
        {
            Assert.Contains($"DROP CONSTRAINT IF EXISTS {constraint};", seventh.Sql);
            Assert.Contains($"ADD CONSTRAINT {constraint}", seventh.Sql);
        }

        Assert.Contains("CREATE TABLE IF NOT EXISTS refund_executions (", seventh.Sql);
        Assert.Contains("refund_request_id uuid          NOT NULL REFERENCES refund_requests (id)", seventh.Sql);
        Assert.Contains("actor             text          NOT NULL CHECK (actor = 'executor')", seventh.Sql);
        Assert.Contains("attempt           integer       NOT NULL CHECK (attempt >= 1)", seventh.Sql);
        Assert.Contains("outcome           text          NOT NULL CHECK (outcome IN ('Executed', 'Failed', 'DeadLettered'))", seventh.Sql);
        Assert.Contains("backend_result    text          NULL CHECK (backend_result IN ('refunded', 'replayed', 'refused'))", seventh.Sql);
        foreach (var code in new[]
        {
            "invalid_request", "order_not_found", "not_client", "order_not_refundable",
            "payment_not_refundable", "amount_mismatch", "currency_mismatch", "idempotency_conflict",
        })
        {
            Assert.Contains($"'{code}'", seventh.Sql);
        }

        Assert.Contains("CREATE INDEX IF NOT EXISTS ix_refund_executions_request ON refund_executions (refund_request_id, recorded_at);", seventh.Sql);
        Assert.Contains("CREATE OR REPLACE FUNCTION refund_executions_append_only()", seventh.Sql);
        Assert.Contains("BEFORE UPDATE OR DELETE ON refund_executions", seventh.Sql);
        Assert.Contains("BEFORE TRUNCATE ON refund_executions", seventh.Sql);
        Assert.Contains("FOR EACH ROW EXECUTE FUNCTION refund_executions_append_only();", seventh.Sql);
        Assert.Contains("FOR EACH STATEMENT EXECUTE FUNCTION refund_executions_append_only();", seventh.Sql);
        Assert.Equal(2, seventh.Sql.Split("CREATE TRIGGER ").Length - 1);
        Assert.Equal(2, seventh.Sql.Split("DROP TRIGGER IF EXISTS ").Length - 1);
        Assert.DoesNotContain("public.", seventh.Sql);
    }

    [Fact]
    public void Embedded_EighthMigrationCreatesFencingTokenSequenceIdempotently()
    {
        var eighth = MigrationCatalog.Embedded[7];

        Assert.Equal(8, eighth.Version);
        Assert.Equal("create_refund_executor_fencing_tokens", eighth.Name);
        Assert.Contains(
            "CREATE SEQUENCE IF NOT EXISTS refund_executor_fencing_tokens AS bigint START WITH 1 INCREMENT BY 1 NO CYCLE;",
            eighth.Sql);
        Assert.Equal(1, eighth.Sql.Split("CREATE SEQUENCE").Length - 1);
        Assert.DoesNotContain("public.", eighth.Sql);
    }

    [Fact]
    public void Embedded_NinthMigrationAddsRefundRequestKind()
    {
        var ninth = MigrationCatalog.Embedded[8];

        Assert.Equal(9, ninth.Version);
        Assert.Equal("add_refund_request_kind", ninth.Name);
        Assert.Contains("ALTER TABLE refund_requests ADD COLUMN IF NOT EXISTS kind text NOT NULL DEFAULT 'refund';", ninth.Sql);
        Assert.Contains("ALTER TABLE refund_requests ALTER COLUMN kind DROP DEFAULT;", ninth.Sql);
        Assert.Contains("ALTER TABLE refund_requests DROP CONSTRAINT IF EXISTS refund_requests_kind_check;", ninth.Sql);
        Assert.Contains("CHECK (kind IN ('refund', 'clawback'))", ninth.Sql);
        // The default is dropped after the backfill, never before.
        Assert.True(
            ninth.Sql.IndexOf("DEFAULT 'refund'", StringComparison.Ordinal) < ninth.Sql.IndexOf("DROP DEFAULT", StringComparison.Ordinal));
        Assert.DoesNotContain("public.", ninth.Sql);
    }

    [Fact]
    public void Embedded_TenthMigrationAddsRefundApprovedAmount()
    {
        var tenth = MigrationCatalog.Embedded[9];

        Assert.Equal(10, tenth.Version);
        Assert.Equal("add_refund_approved_amount", tenth.Name);
        Assert.Contains("ALTER TABLE refund_requests ADD COLUMN IF NOT EXISTS approved_amount numeric(12,2) NULL;", tenth.Sql);
        Assert.Contains("ALTER TABLE refund_decisions ADD COLUMN IF NOT EXISTS approved_amount numeric(12,2) NULL;", tenth.Sql);
        Assert.Contains(
            "WHERE status IN ('Approved', 'Executed', 'Failed', 'DeadLettered') AND approved_amount IS NULL;", tenth.Sql);
        foreach (var constraint in new[]
        {
            "refund_requests DROP CONSTRAINT IF EXISTS refund_requests_approved_amount_check",
            "refund_requests DROP CONSTRAINT IF EXISTS refund_requests_approved_amount_status_check",
            "refund_decisions DROP CONSTRAINT IF EXISTS refund_decisions_approved_amount_check",
            "refund_decisions DROP CONSTRAINT IF EXISTS refund_decisions_approve_amount_required",
        })
        {
            Assert.Contains(constraint, tenth.Sql);
        }

        Assert.Contains("CHECK (approved_amount IS NULL OR (approved_amount > 0 AND approved_amount <= amount))", tenth.Sql);
        Assert.Contains("CHECK ((status IN ('Approved', 'Executed', 'Failed', 'DeadLettered')) = (approved_amount IS NOT NULL))", tenth.Sql);
        Assert.Contains("CHECK ((action = 'Approve') = (approved_amount IS NOT NULL)) NOT VALID;", tenth.Sql);
        // The backfill runs before the status check is added, never after.
        Assert.True(
            tenth.Sql.IndexOf("UPDATE refund_requests", StringComparison.Ordinal)
                < tenth.Sql.IndexOf("ADD CONSTRAINT refund_requests_approved_amount_status_check", StringComparison.Ordinal));
        // refund_decisions is append-only: never updated.
        Assert.DoesNotContain("UPDATE refund_decisions", tenth.Sql);
        Assert.DoesNotContain("public.", tenth.Sql);
    }

    [Fact]
    public void Embedded_EleventhMigrationIndexesRefundRequestsByOrder()
    {
        var eleventh = MigrationCatalog.Embedded[10];

        Assert.Equal(11, eleventh.Version);
        Assert.Equal("index_refund_requests_order", eleventh.Name);
        Assert.Contains(
            "CREATE INDEX IF NOT EXISTS ix_refund_requests_tenant_order_status ON refund_requests (tenant_id, order_id, status)",
            eleventh.Sql);
        // Migrations run in a transaction, where CREATE INDEX CONCURRENTLY is not allowed.
        Assert.DoesNotContain("CONCURRENTLY", eleventh.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("public.", eleventh.Sql);
    }

    [Fact]
    public void Embedded_TwelfthMigrationCreatesTheMarketplaceRefundLedger()
    {
        var twelfth = MigrationCatalog.Embedded[11];

        Assert.Equal(12, twelfth.Version);
        Assert.Equal("create_marketplace_refund_ledger", twelfth.Name);
        Assert.Contains("CREATE TABLE IF NOT EXISTS marketplace_payment_refunds", twelfth.Sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS marketplace_refund_records", twelfth.Sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS marketplace_refund_fencing", twelfth.Sql);
        Assert.Contains("ON CONFLICT (id) DO NOTHING", twelfth.Sql);
        Assert.Contains("CREATE ROLE supportpilot_marketplace_reader NOLOGIN", twelfth.Sql);
        // The reader role gets SELECT on the ledger, USAGE on public and on the migrations' schema, and nothing else.
        var grants = twelfth.Sql.Split('\n').Where(line => line.TrimStart().StartsWith("GRANT", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(
            [
                "GRANT SELECT ON marketplace_payment_refunds TO supportpilot_marketplace_reader;",
                "GRANT USAGE ON SCHEMA public TO supportpilot_marketplace_reader;",
            ],
            grants.Select(line => line.Trim()));
        Assert.Contains("EXECUTE format('GRANT USAGE ON SCHEMA %I TO supportpilot_marketplace_reader', current_schema());", twelfth.Sql);
        // CREATE is revoked from the reader on both schemas. PUBLIC's grant is left to the operator (README, role setup).
        Assert.Contains("REVOKE CREATE ON SCHEMA public FROM supportpilot_marketplace_reader;", twelfth.Sql);
        Assert.Contains("EXECUTE format('REVOKE CREATE ON SCHEMA %I FROM supportpilot_marketplace_reader', current_schema());", twelfth.Sql);
        Assert.DoesNotContain("GRANT CREATE", twelfth.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT ALL", twelfth.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("public.", twelfth.Sql);
    }

    [Fact]
    public void Embedded_ThirteenthMigrationAddsTicketPublishedAt()
    {
        var thirteenth = MigrationCatalog.Embedded[12];

        Assert.Equal(13, thirteenth.Version);
        Assert.Equal("add_ticket_published_at", thirteenth.Name);
        Assert.Contains("ALTER TABLE tickets ADD COLUMN IF NOT EXISTS published_at timestamptz NULL;", thirteenth.Sql);
        Assert.Contains("UPDATE tickets SET published_at = created_at WHERE published_at IS NULL;", thirteenth.Sql);
        Assert.Contains(
            "CREATE INDEX IF NOT EXISTS ix_tickets_unpublished ON tickets (created_at, id) WHERE published_at IS NULL;",
            thirteenth.Sql);
        // The column exists before the backfill, and the backfill runs before the index, so the index starts empty.
        Assert.True(
            thirteenth.Sql.IndexOf("ADD COLUMN", StringComparison.Ordinal) < thirteenth.Sql.IndexOf("UPDATE tickets", StringComparison.Ordinal));
        Assert.True(
            thirteenth.Sql.IndexOf("UPDATE tickets", StringComparison.Ordinal) < thirteenth.Sql.IndexOf("CREATE INDEX", StringComparison.Ordinal));
        // Migrations run in a transaction, where CREATE INDEX CONCURRENTLY is not allowed.
        Assert.DoesNotContain("CONCURRENTLY", thirteenth.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("public.", thirteenth.Sql);
    }

    [Fact]
    public void Parse_OrdersByVersion()
    {
        var migrations = MigrationCatalog.Parse(
        [
            File("0003_third.sql", "SELECT 3"),
            File("0001_first.sql", "SELECT 1"),
            File("0002_second_2.sql", "SELECT 2"),
        ]);

        Assert.Equal(
            [new Migration(1, "first", "SELECT 1"), new Migration(2, "second_2", "SELECT 2"), new Migration(3, "third", "SELECT 3")],
            migrations);
    }

    [Fact]
    public void Parse_NoFiles_ReturnsEmpty()
    {
        Assert.Empty(MigrationCatalog.Parse([]));
    }

    public static TheoryData<string[], string> InvalidCatalogs => new()
    {
        { ["1_x.sql"], "1_x.sql" },
        { ["0001-x.sql"], "0001-x.sql" },
        { ["0001_X.sql"], "0001_X.sql" },
        { ["abcd_x.sql"], "abcd_x.sql" },
        { ["0001_x.txt"], "0001_x.txt" },
        { ["0001_.sql"], "0001_.sql" },
        { ["0001_a.sql", "0001_b.sql"], "0001_b.sql" },
        { ["0001_a.sql", "0003_c.sql"], "0003_c.sql" },
        { ["0002_b.sql"], "0002_b.sql" },
    };

    [Theory]
    [MemberData(nameof(InvalidCatalogs))]
    public void Parse_Invalid_Throws(string[] fileNames, string offendingFile)
    {
        var files = fileNames.Select(name => File(name, "SELECT 1"));

        var exception = Assert.Throws<InvalidOperationException>(() => MigrationCatalog.Parse(files));

        Assert.Contains($"'{offendingFile}'", exception.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n\t")]
    public void Parse_EmptySql_Throws(string sql)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            MigrationCatalog.Parse([File("0001_a.sql", "SELECT 1"), File("0002_empty.sql", sql)]));

        Assert.Contains("'0002_empty.sql'", exception.Message);
    }

    private static KeyValuePair<string, string> File(string name, string sql) => new(name, sql);

    private static string Normalize(string sql) => sql.Replace("\r\n", "\n").Trim();
}
