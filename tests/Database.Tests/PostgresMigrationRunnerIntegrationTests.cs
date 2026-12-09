using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace SupportPilot.Database.Tests;

/// <summary>
/// Opt-in tests against the real PostgreSQL from infra/docker-compose.yml. Run with
/// SUPPORTPILOT_INTEGRATION_TESTS=1. The connection string is ConnectionStrings__Postgres if set,
/// otherwise the compose default on POSTGRES_PORT (default 5432). Each test works in its own
/// temporary schema (through the connection's search_path) and drops it afterwards; public is never touched.
/// </summary>
public class PostgresMigrationRunnerIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";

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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FreshSchema_AppliesThenIsIdempotent()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();

        var first = await NewRunner(schema.DataSource, MigrationCatalog.Embedded).MigrateAsync(Ct);
        var journalAfterFirst = await ReadJournalAsync(schema.DataSource);
        var second = await NewRunner(schema.DataSource, MigrationCatalog.Embedded).MigrateAsync(Ct);

        Assert.Equal([(1, "create_tickets"), (2, "add_ticket_answer"), (3, "create_policy_chunks"), (4, "create_refund_requests"), (5, "create_refund_decisions"), (6, "add_refund_execution"), (7, "harden_refund_execution"), (8, "create_refund_executor_fencing_tokens"), (9, "add_refund_request_kind"), (10, "add_refund_approved_amount"), (11, "index_refund_requests_order"), (12, "create_marketplace_refund_ledger"), (13, "add_ticket_published_at")], first.Select(migration => (migration.Version, migration.Name)));
        Assert.Empty(second);
        Assert.Equal([(1, "create_tickets"), (2, "add_ticket_answer"), (3, "create_policy_chunks"), (4, "create_refund_requests"), (5, "create_refund_decisions"), (6, "add_refund_execution"), (7, "harden_refund_execution"), (8, "create_refund_executor_fencing_tokens"), (9, "add_refund_request_kind"), (10, "add_refund_approved_amount"), (11, "index_refund_requests_order"), (12, "create_marketplace_refund_ledger"), (13, "add_ticket_published_at")], journalAfterFirst.Select(row => (row.Version, row.Name)));
        Assert.Equal(journalAfterFirst, await ReadJournalAsync(schema.DataSource));
        Assert.True(await ExistsAsync(schema.DataSource, "tickets"));
        Assert.True(await ExistsAsync(schema.DataSource, "ix_tickets_tenant_id"));
        Assert.True(await ExistsAsync(schema.DataSource, PostgresMigrationRunner.JournalTable));
        Assert.True(await ColumnExistsAsync(schema.DataSource, "answer"));
        Assert.True(await ColumnExistsAsync(schema.DataSource, "answered_at"));
        Assert.True(await ExistsAsync(schema.DataSource, "policy_chunks"));
        Assert.True(await ExistsAsync(schema.DataSource, "refund_requests"));
        Assert.True(await ExistsAsync(schema.DataSource, "ux_refund_requests_pending_order"));
        Assert.True(await ExistsAsync(schema.DataSource, "ix_refund_requests_tenant_status"));
        Assert.True(await ExistsAsync(schema.DataSource, "refund_decisions"));
        Assert.True(await ExistsAsync(schema.DataSource, "ix_refund_decisions_request"));
        // 0007 replaced the queue index of 0006.
        Assert.False(await ExistsAsync(schema.DataSource, "ix_refund_requests_approved"));
        Assert.True(await ExistsAsync(schema.DataSource, "ix_refund_requests_execution_queue"));
        Assert.True(await ExistsAsync(schema.DataSource, "refund_executions"));
        Assert.True(await ExistsAsync(schema.DataSource, "ix_refund_executions_request"));
        Assert.True(await ColumnExistsAsync(schema.DataSource, "attempt_count", "refund_requests"));
        Assert.True(await ColumnExistsAsync(schema.DataSource, "next_attempt_at", "refund_requests"));
        Assert.Equal(["refund_decisions_no_truncate", "refund_decisions_no_update_delete"], await TriggersAsync(schema.DataSource));
        Assert.Equal(["refund_executions_no_truncate", "refund_executions_no_update_delete"], await TriggersAsync(schema.DataSource, "refund_executions"));
        Assert.True(await SequenceExistsAsync(schema.DataSource, "refund_executor_fencing_tokens"));

        // The audit migration's SQL itself is idempotent: running it again keeps one copy of each trigger.
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[4].Sql);
        Assert.Equal(["refund_decisions_no_truncate", "refund_decisions_no_update_delete"], await TriggersAsync(schema.DataSource));

        // So are the execution migrations': their constraints are dropped and added again.
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[5].Sql);
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[6].Sql);
        Assert.Equal(["refund_executions_no_truncate", "refund_executions_no_update_delete"], await TriggersAsync(schema.DataSource, "refund_executions"));

        // And the fencing token migration's: the sequence is kept, and with it the tokens already handed out.
        await using (var next = schema.DataSource.CreateCommand("SELECT nextval('refund_executor_fencing_tokens')"))
        {
            Assert.Equal(1L, await next.ExecuteScalarAsync(Ct));
        }

        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[7].Sql);
        Assert.True(await SequenceExistsAsync(schema.DataSource, "refund_executor_fencing_tokens"));
        await using (var next = schema.DataSource.CreateCommand("SELECT nextval('refund_executor_fencing_tokens')"))
        {
            Assert.Equal(2L, await next.ExecuteScalarAsync(Ct));
        }

        // And the kind migration's: the column, its check and the missing default stay as they are.
        Assert.True(await ColumnExistsAsync(schema.DataSource, "kind", "refund_requests"));
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[8].Sql);
        Assert.True(await ColumnExistsAsync(schema.DataSource, "kind", "refund_requests"));

        // And the approved amount migration's: the columns stay, the constraints are dropped and added again.
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[9].Sql);
        Assert.True(await ColumnExistsAsync(schema.DataSource, "approved_amount", "refund_requests"));
        Assert.True(await ColumnExistsAsync(schema.DataSource, "approved_amount", "refund_decisions"));

        // And the order index migration's: the index is kept, not created twice.
        Assert.True(await ExistsAsync(schema.DataSource, "ix_refund_requests_tenant_order_status"));
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[10].Sql);
        Assert.True(await ExistsAsync(schema.DataSource, "ix_refund_requests_tenant_order_status"));
        Assert.Equal(
            "CREATE INDEX ix_refund_requests_tenant_order_status ON refund_requests USING btree (tenant_id, order_id, status)",
            await IndexDefinitionAsync(schema.DataSource, "ix_refund_requests_tenant_order_status"));

        // And the ledger migration's: the tables, the one fencing row and the role grant stay as they are.
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[11].Sql);
        Assert.True(await ExistsAsync(schema.DataSource, "marketplace_payment_refunds"));
        Assert.Equal(1L, await ScalarAsync<long>(schema.DataSource, "SELECT count(*) FROM marketplace_refund_fencing"));
    }

    [Fact]
    public async Task MarketplaceLedger_CreatesTheTablesAndTheEmptyFencingRow()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();

        await NewRunner(schema.DataSource, MigrationCatalog.Embedded).MigrateAsync(Ct);

        Assert.True(await ExistsAsync(schema.DataSource, "marketplace_payment_refunds"));
        Assert.True(await ExistsAsync(schema.DataSource, "marketplace_refund_records"));
        Assert.True(await ExistsAsync(schema.DataSource, "marketplace_refund_fencing"));
        Assert.Equal(
            1L,
            await ScalarAsync<long>(schema.DataSource, "SELECT count(*) FROM marketplace_refund_fencing WHERE id = 1 AND highest_token IS NULL"));
        Assert.Equal(0L, await ScalarAsync<long>(schema.DataSource, "SELECT count(*) FROM marketplace_payment_refunds"));

        // The checks: a second fencing row, a non-positive token or amount, a bad currency or kind are all rejected.
        foreach (var sql in new[]
        {
            "INSERT INTO marketplace_refund_fencing (id, highest_token) VALUES (2, NULL)",
            "UPDATE marketplace_refund_fencing SET highest_token = 0",
            "INSERT INTO marketplace_payment_refunds VALUES ('acme', 'pay-1001', 0, now())",
            "INSERT INTO marketplace_refund_records VALUES ('acme', 'k', 'ord-1001', 'usr-1001', '{pay-1001}', 1, 'usd', 'HeldFunds', now())",
            "INSERT INTO marketplace_refund_records VALUES ('acme', 'k', 'ord-1001', 'usr-1001', '{pay-1001}', 1, 'USD', 'Other', now())",
            "INSERT INTO marketplace_refund_records VALUES ('acme', 'k', 'ord-1001', 'usr-1001', '{pay-1001}', 0, 'USD', 'HeldFunds', now())",
        })
        {
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(schema.DataSource, sql));
        }
    }

    [Fact]
    public async Task MarketplaceLedger_ReaderRoleCanOnlySelectTheLedger()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await NewRunner(schema.DataSource, MigrationCatalog.Embedded).MigrateAsync(Ct);

        Assert.True(await ScalarAsync<bool>(
            schema.DataSource, "SELECT EXISTS (SELECT FROM pg_roles WHERE rolname = 'supportpilot_marketplace_reader')"));
        // The role cannot log in by itself: a login role joins it (README, role setup).
        Assert.False(await ScalarAsync<bool>(
            schema.DataSource, "SELECT rolcanlogin FROM pg_roles WHERE rolname = 'supportpilot_marketplace_reader'"));

        Assert.True(await ReaderHasPrivilegeAsync(schema.DataSource, "marketplace_payment_refunds", "SELECT"));
        foreach (var privilege in new[] { "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER" })
        {
            Assert.False(await ReaderHasPrivilegeAsync(schema.DataSource, "marketplace_payment_refunds", privilege), privilege);
        }

        string[] otherTables =
        [
            "tickets", "refund_requests", "refund_decisions", "refund_executions", "marketplace_refund_records",
            "marketplace_refund_fencing", "policy_chunks", PostgresMigrationRunner.JournalTable,
        ];
        foreach (var table in otherTables)
        {
            foreach (var privilege in new[] { "SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER" })
            {
                Assert.False(await ReaderHasPrivilegeAsync(schema.DataSource, table, privilege), $"{table} {privilege}");
            }
        }

        // USAGE to resolve the ledger, never CREATE: on public and on the schema the migrations ran in.
        foreach (var name in new[] { "public", await ScalarAsync<string>(schema.DataSource, "SELECT current_schema()") })
        {
            Assert.True(await ReaderHasSchemaPrivilegeAsync(schema.DataSource, name, "USAGE"), $"{name} USAGE");
            Assert.False(await ReaderHasSchemaPrivilegeAsync(schema.DataSource, name, "CREATE"), $"{name} CREATE");
        }
    }

    [Fact]
    public async Task MarketplaceLedger_AppliesInASecondSchemaWithTheExistingRole()
    {
        SkipUnlessOptedIn();
        // The role is cluster-wide: a second schema (or database) that migrates finds it and only adds its own grant.
        await using var first = await TempSchema.CreateAsync();
        await using var second = await TempSchema.CreateAsync();

        await NewRunner(first.DataSource, MigrationCatalog.Embedded).MigrateAsync(Ct);
        await NewRunner(second.DataSource, MigrationCatalog.Embedded).MigrateAsync(Ct);
        await ExecuteAsync(second.DataSource, MigrationCatalog.Embedded[11].Sql);

        Assert.True(await ReaderHasPrivilegeAsync(first.DataSource, "marketplace_payment_refunds", "SELECT"));
        Assert.True(await ReaderHasPrivilegeAsync(second.DataSource, "marketplace_payment_refunds", "SELECT"));
        Assert.True(await ReaderHasSchemaPrivilegeAsync(second.DataSource, await ScalarAsync<string>(second.DataSource, "SELECT current_schema()"), "USAGE"));
        Assert.False(await ReaderHasSchemaPrivilegeAsync(second.DataSource, "public", "CREATE"));
        Assert.Equal(1L, await ScalarAsync<long>(second.DataSource, "SELECT count(*) FROM marketplace_refund_fencing"));
    }

    // Resolves the table through the search_path, so it checks the test's schema only.
    private static async Task<bool> ReaderHasPrivilegeAsync(NpgsqlDataSource dataSource, string table, string privilege)
    {
        await using var command = dataSource.CreateCommand("SELECT has_table_privilege('supportpilot_marketplace_reader', $1, $2)");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = table });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = privilege });
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<bool> ReaderHasSchemaPrivilegeAsync(NpgsqlDataSource dataSource, string schema, string privilege)
    {
        await using var command = dataSource.CreateCommand("SELECT has_schema_privilege('supportpilot_marketplace_reader', $1, $2)");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = schema });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = privilege });
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    // The index's definition without its schema, from the test's schema only.
    private static async Task<string?> IndexDefinitionAsync(NpgsqlDataSource dataSource, string index)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT replace(indexdef, schemaname || '.', '') FROM pg_indexes WHERE schemaname = current_schema() AND indexname = $1");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = index });
        return (string?)await command.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task RefundApprovedAmountMigration_BackfillsDecidedRowsThenRequiresTheAmount()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await NewRunner(schema.DataSource, MigrationCatalog.Embedded.Take(9).ToArray()).MigrateAsync(Ct);
        var ticketId = Guid.CreateVersion7();
        await ExecuteAsync(
            schema.DataSource,
            $"INSERT INTO tickets (id, tenant_id, requester_id, subject, body, status, created_at) VALUES ('{ticketId}', 'acme', 'usr-1001', 's', 'b', 'Answered', now())");
        var byStatus = new Dictionary<string, Guid>();
        foreach (var status in new[] { "Pending", "Approved", "Rejected", "Executed", "Failed", "DeadLettered" })
        {
            byStatus[status] = await InsertLegacyRequestAsync(schema.DataSource, ticketId, status);
        }

        // A legacy Approve and a Reject decision, written before 0010.
        var legacyApprove = Guid.CreateVersion7();
        await ExecuteAsync(schema.DataSource, InsertDecision(legacyApprove, byStatus["Approved"], "Approve", approvedAmount: null, withColumn: false));
        await ExecuteAsync(schema.DataSource, InsertDecision(Guid.CreateVersion7(), byStatus["Rejected"], "Reject", approvedAmount: null, withColumn: false));

        var applied = await NewRunner(schema.DataSource, MigrationCatalog.Embedded).MigrateAsync(Ct);

        Assert.Equal([10, 11, 12, 13], applied.Select(migration => migration.Version));
        foreach (var (status, id) in byStatus)
        {
            await using var read = schema.DataSource.CreateCommand($"SELECT approved_amount FROM refund_requests WHERE id = '{id}'");
            var expected = status is "Pending" or "Rejected" ? (object)DBNull.Value : 450.00m;
            Assert.Equal(expected, await read.ExecuteScalarAsync(Ct));
        }

        // The pre-existing Approve row is accepted with a NULL amount (read as the full amount).
        await using (var legacy = schema.DataSource.CreateCommand($"SELECT approved_amount FROM refund_decisions WHERE id = '{legacyApprove}'"))
        {
            Assert.Equal(DBNull.Value, await legacy.ExecuteScalarAsync(Ct));
        }

        // An Approved row without approved_amount is refused, and so is an approved_amount above amount or of zero.
        await AssertCheckViolationAsync(
            schema.DataSource,
            $"UPDATE refund_requests SET approved_amount = NULL WHERE id = '{byStatus["Approved"]}'",
            "refund_requests_approved_amount_status_check");
        await AssertCheckViolationAsync(
            schema.DataSource,
            $"UPDATE refund_requests SET approved_amount = 450.01 WHERE id = '{byStatus["Approved"]}'",
            "refund_requests_approved_amount_check");
        await AssertCheckViolationAsync(
            schema.DataSource,
            $"UPDATE refund_requests SET approved_amount = 0 WHERE id = '{byStatus["Executed"]}'",
            "refund_requests_approved_amount_check");
        // A Pending row with an approved amount is refused too.
        await AssertCheckViolationAsync(
            schema.DataSource,
            $"UPDATE refund_requests SET approved_amount = 100 WHERE id = '{byStatus["Pending"]}'",
            "refund_requests_approved_amount_status_check");
        await ExecuteAsync(schema.DataSource, $"UPDATE refund_requests SET approved_amount = 225.00 WHERE id = '{byStatus["Approved"]}'");

        // A new Approve decision must carry its amount, within the proposed amount; a Reject decision must not.
        await AssertCheckViolationAsync(
            schema.DataSource,
            InsertDecision(Guid.CreateVersion7(), byStatus["Approved"], "Approve", approvedAmount: null),
            "refund_decisions_approve_amount_required");
        await AssertCheckViolationAsync(
            schema.DataSource,
            InsertDecision(Guid.CreateVersion7(), byStatus["Approved"], "Approve", approvedAmount: 450.01m),
            "refund_decisions_approved_amount_check");
        await AssertCheckViolationAsync(
            schema.DataSource,
            InsertDecision(Guid.CreateVersion7(), byStatus["Rejected"], "Reject", approvedAmount: 100m),
            "refund_decisions_approve_amount_required",
            "refund_decisions_approved_amount_check");
        await ExecuteAsync(schema.DataSource, InsertDecision(Guid.CreateVersion7(), byStatus["Approved"], "Approve", approvedAmount: 225.00m));
        await ExecuteAsync(schema.DataSource, InsertDecision(Guid.CreateVersion7(), byStatus["Rejected"], "Reject", approvedAmount: null));

        // Re-running the SQL keeps the pre-existing row and every constraint.
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[9].Sql);
        await AssertCheckViolationAsync(
            schema.DataSource,
            InsertDecision(Guid.CreateVersion7(), byStatus["Approved"], "Approve", approvedAmount: null),
            "refund_decisions_approve_amount_required");
    }

    // A 450.00 USD request for acme ord-1001 in the given status, as written before 0010 (no approved_amount).
    private static async Task<Guid> InsertLegacyRequestAsync(NpgsqlDataSource dataSource, Guid ticketId, string status)
    {
        var id = Guid.CreateVersion7();
        var decided = status == "Pending" ? "NULL, NULL" : "now(), 'key-a'";
        var executedAt = status is "Executed" or "Failed" or "DeadLettered" ? "now()" : "NULL";
        var failure = status == "Failed" ? "'not_client'" : "NULL";
        await ExecuteAsync(
            dataSource,
            "INSERT INTO refund_requests (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, decided_at, decided_by, executed_at, failure_reason, kind) "
            + $"VALUES ('{id}', 'acme', '{ticketId}', 'usr-1001', 'ord-1001', ARRAY['pay-1001'], 450.00, 'USD', 'r', '{status}', now(), {decided}, {executedAt}, {failure}, 'refund')");
        return id;
    }

    private static string InsertDecision(Guid id, Guid requestId, string action, decimal? approvedAmount, bool withColumn = true) =>
        "INSERT INTO refund_decisions (id, tenant_id, refund_request_id, action, approver, key_name, decided_at, amount, currency, resulting_status"
        + (withColumn ? ", approved_amount" : "")
        + $") VALUES ('{id}', 'acme', '{requestId}', '{action}', 'key-a', 'key-a', now(), 450.00, 'USD', '{(action == "Approve" ? "Approved" : "Rejected")}'"
        + (withColumn ? ", " + (approvedAmount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL") : "")
        + ")";

    // A row that breaks several checks is refused by whichever PostgreSQL evaluates first.
    private static async Task AssertCheckViolationAsync(NpgsqlDataSource dataSource, string sql, params string[] constraints)
    {
        var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(dataSource, sql));
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        Assert.Contains(refused.ConstraintName, constraints);
    }

    [Fact]
    public async Task RefundRequestKindMigration_BackfillsRefundThenRequiresAValidKind()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await NewRunner(schema.DataSource, MigrationCatalog.Embedded.Take(8).ToArray()).MigrateAsync(Ct);
        var ticketId = Guid.CreateVersion7();
        var existingId = Guid.CreateVersion7();
        await ExecuteAsync(schema.DataSource, $"""
            INSERT INTO tickets (id, tenant_id, requester_id, subject, body, status, created_at)
            VALUES ('{ticketId}', 'acme', 'usr-1001', 's', 'b', 'Answered', now());
            INSERT INTO refund_requests (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at)
            VALUES ('{existingId}', 'acme', '{ticketId}', 'usr-1001', 'ord-1001', ARRAY['pay-1001'], 450.00, 'USD', 'r', 'Pending', now());
            """);

        var applied = await NewRunner(schema.DataSource, MigrationCatalog.Embedded.Take(9).ToArray()).MigrateAsync(Ct);

        Assert.Equal([9], applied.Select(migration => migration.Version));
        await using (var read = schema.DataSource.CreateCommand($"SELECT kind FROM refund_requests WHERE id = '{existingId}'"))
        {
            Assert.Equal("refund", await read.ExecuteScalarAsync(Ct));
        }

        await using (var columnDefault = schema.DataSource.CreateCommand(
            "SELECT column_default FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'refund_requests' AND column_name = 'kind'"))
        {
            Assert.Equal(DBNull.Value, await columnDefault.ExecuteScalarAsync(Ct));
        }

        var missing = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(schema.DataSource, InsertRequest(ticketId, null)));
        Assert.Equal(PostgresErrorCodes.NotNullViolation, missing.SqlState);
        foreach (var invalid in new[] { "partial", "Clawback", "" })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(schema.DataSource, InsertRequest(ticketId, invalid)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
            Assert.Equal("refund_requests_kind_check", refused.ConstraintName);
        }

        await ExecuteAsync(schema.DataSource, InsertRequest(ticketId, "clawback"));
        await using (var count = schema.DataSource.CreateCommand("SELECT count(*) FROM refund_requests WHERE kind = 'clawback'"))
        {
            Assert.Equal(1L, await count.ExecuteScalarAsync(Ct));
        }
    }

    // A Pending request for acme ord-1008, with the given kind or (null) without the kind column.
    private static string InsertRequest(Guid ticketId, string? kind) =>
        "INSERT INTO refund_requests (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at"
        + (kind is null ? "" : ", kind")
        + $") VALUES ('{Guid.CreateVersion7()}', 'acme', '{ticketId}', 'usr-1003', 'ord-1008', ARRAY['pay-1008'], 250.00, 'EUR', 'r', 'Pending', now()"
        + (kind is null ? "" : $", '{kind}'")
        + ")";

    [Fact]
    public async Task ExistingJob004Schema_IsAdoptedWithoutDataLoss()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await ExecuteAsync(schema.DataSource, Job004SchemaSql);
        var id = Guid.CreateVersion7();
        await using (var insert = schema.DataSource.CreateCommand(
            "INSERT INTO tickets (id, tenant_id, requester_id, subject, body, status, created_at) VALUES ($1, 'acme', 'user-42', 's', 'b', 'Pending', now())"))
        {
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
            await insert.ExecuteNonQueryAsync(Ct);
        }

        var applied = await NewRunner(schema.DataSource, MigrationCatalog.Embedded).MigrateAsync(Ct);

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13], applied.Select(migration => migration.Version));
        Assert.Equal(
            [(1, "create_tickets"), (2, "add_ticket_answer"), (3, "create_policy_chunks"), (4, "create_refund_requests"), (5, "create_refund_decisions"), (6, "add_refund_execution"), (7, "harden_refund_execution"), (8, "create_refund_executor_fencing_tokens"), (9, "add_refund_request_kind"), (10, "add_refund_approved_amount"), (11, "index_refund_requests_order"), (12, "create_marketplace_refund_ledger"), (13, "add_ticket_published_at")],
            (await ReadJournalAsync(schema.DataSource)).Select(row => (row.Version, row.Name)));
        await using var read = schema.DataSource.CreateCommand(
            "SELECT count(*) FROM tickets WHERE id = $1 AND tenant_id = 'acme' AND answer IS NULL AND answered_at IS NULL");
        read.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        Assert.Equal(1L, await read.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task ConcurrentRunners_ApplyOnce()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using var firstSource = NpgsqlDataSource.Create(schema.ConnectionString);
        await using var secondSource = NpgsqlDataSource.Create(schema.ConnectionString);

        var results = await Task.WhenAll(
            Task.Run(() => NewRunner(firstSource, MigrationCatalog.Embedded).MigrateAsync(Ct), Ct),
            Task.Run(() => NewRunner(secondSource, MigrationCatalog.Embedded).MigrateAsync(Ct), Ct));

        Assert.Equal(1, results.Count(result => result.Any(migration => migration.Version == 1)));
        Assert.Equal(1, results.Count(result => result.Count == 0));
        var journal = await ReadJournalAsync(schema.DataSource);
        Assert.Equal(MigrationCatalog.Embedded.Select(migration => migration.Version), journal.Select(row => row.Version));
    }

    [Fact]
    public async Task FailingMigration_RollsBackEverythingAndReleasesLock()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var broken = MigrationCatalog.Parse(
        [
            new("0001_create_tickets.sql", MigrationCatalog.Embedded[0].Sql),
            new("0002_broken.sql", "THIS IS NOT SQL"),
        ]);

        await Assert.ThrowsAsync<PostgresException>(() => NewRunner(schema.DataSource, broken).MigrateAsync(Ct));

        Assert.False(await ExistsAsync(schema.DataSource, "tickets"));
        Assert.False(await ExistsAsync(schema.DataSource, "ix_tickets_tenant_id"));
        Assert.False(await ExistsAsync(schema.DataSource, PostgresMigrationRunner.JournalTable));

        // The advisory lock went with the rolled-back transaction: a new run does not wait for it.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var stopwatch = Stopwatch.StartNew();
        var applied = await NewRunner(schema.DataSource, MigrationCatalog.Embedded).MigrateAsync(timeout.Token);
        stopwatch.Stop();

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13], applied.Select(migration => migration.Version));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13], (await ReadJournalAsync(schema.DataSource)).Select(row => row.Version));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task Cancellation_WhileWaitingForTheLock_Stops()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using var holder = await schema.DataSource.OpenConnectionAsync(Ct);
        await using var holding = await holder.BeginTransactionAsync(Ct);
        await using (var takeLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", holder, holding))
        {
            takeLock.Parameters.Add(new NpgsqlParameter<long> { TypedValue = PostgresMigrationRunner.AdvisoryLockKey });
            await takeLock.ExecuteNonQueryAsync(Ct);
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NewRunner(schema.DataSource, MigrationCatalog.Embedded).MigrateAsync(cancel.Token));

        await holding.RollbackAsync(Ct);
        Assert.False(await ExistsAsync(schema.DataSource, PostgresMigrationRunner.JournalTable));
    }

    private static void SkipUnlessOptedIn() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);

    private static PostgresMigrationRunner NewRunner(NpgsqlDataSource dataSource, IReadOnlyList<Migration> migrations) =>
        new(dataSource, migrations, NullLogger<PostgresMigrationRunner>.Instance);

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    // Resolves the name through the search_path, so it only finds objects in the test's schema.
    private static async Task<bool> ExistsAsync(NpgsqlDataSource dataSource, string relation)
    {
        await using var command = dataSource.CreateCommand("SELECT to_regclass($1) IS NOT NULL");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = relation });
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }

    // Looks in the test's schema only.
    private static async Task<bool> SequenceExistsAsync(NpgsqlDataSource dataSource, string sequence)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM information_schema.sequences WHERE sequence_schema = current_schema() AND sequence_name = $1)");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = sequence });
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }

    // Looks in the test's schema only (the first entry of the search_path).
    private static async Task<bool> ColumnExistsAsync(NpgsqlDataSource dataSource, string column, string table = "tickets")
    {
        await using var command = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = $2 AND column_name = $1)");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = column });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = table });
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }

    // The user triggers on the table (refund_decisions by default) in the test's schema, by name.
    private static async Task<List<string>> TriggersAsync(NpgsqlDataSource dataSource, string table = "refund_decisions")
    {
        await using var command = dataSource.CreateCommand("""
            SELECT t.tgname
            FROM pg_trigger t
            JOIN pg_class c ON c.oid = t.tgrelid
            WHERE c.relname = $1 AND c.relnamespace = current_schema()::regnamespace AND NOT t.tgisinternal
            ORDER BY t.tgname
            """);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = table });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var names = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task<List<(int Version, string Name, DateTimeOffset AppliedAt)>> ReadJournalAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand($"SELECT version, name, applied_at FROM {PostgresMigrationRunner.JournalTable} ORDER BY version");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(int, string, DateTimeOffset)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return rows;
    }

    private sealed class TempSchema : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _admin;
        private readonly string _name;

        private TempSchema(NpgsqlDataSource admin, string name, string connectionString)
        {
            _admin = admin;
            _name = name;
            ConnectionString = connectionString;
            DataSource = NpgsqlDataSource.Create(connectionString);
        }

        public string ConnectionString { get; }

        public NpgsqlDataSource DataSource { get; }

        public static async Task<TempSchema> CreateAsync()
        {
            var baseConnectionString = BaseConnectionString();
            var admin = NpgsqlDataSource.Create(baseConnectionString);
            var name = $"mig_test_{Guid.NewGuid():N}";
            await using (var create = admin.CreateCommand($"CREATE SCHEMA {name}"))
            {
                await create.ExecuteNonQueryAsync(Ct);
            }

            var builder = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = name };
            return new TempSchema(admin, name, builder.ConnectionString);
        }

        public async ValueTask DisposeAsync()
        {
            await DataSource.DisposeAsync();
            await using (var drop = _admin.CreateCommand($"DROP SCHEMA IF EXISTS {_name} CASCADE"))
            {
                await drop.ExecuteNonQueryAsync(CancellationToken.None);
            }

            await _admin.DisposeAsync();
        }

        private static string BaseConnectionString()
        {
            var configured = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return configured;
            }

            var port = Environment.GetEnvironmentVariable("POSTGRES_PORT");
            return $"Host=localhost;Port={(string.IsNullOrWhiteSpace(port) ? "5432" : port)};Database=supportpilot;Username=supportpilot;Password=supportpilot";
        }
    }
}
