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

        Assert.Equal([(1, "create_tickets"), (2, "add_ticket_answer"), (3, "create_policy_chunks"), (4, "create_refund_requests"), (5, "create_refund_decisions"), (6, "add_refund_execution"), (7, "harden_refund_execution"), (8, "create_refund_executor_fencing_tokens"), (9, "add_refund_request_kind")], first.Select(migration => (migration.Version, migration.Name)));
        Assert.Empty(second);
        Assert.Equal([(1, "create_tickets"), (2, "add_ticket_answer"), (3, "create_policy_chunks"), (4, "create_refund_requests"), (5, "create_refund_decisions"), (6, "add_refund_execution"), (7, "harden_refund_execution"), (8, "create_refund_executor_fencing_tokens"), (9, "add_refund_request_kind")], journalAfterFirst.Select(row => (row.Version, row.Name)));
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

        var applied = await NewRunner(schema.DataSource, MigrationCatalog.Embedded).MigrateAsync(Ct);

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

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9], applied.Select(migration => migration.Version));
        Assert.Equal(
            [(1, "create_tickets"), (2, "add_ticket_answer"), (3, "create_policy_chunks"), (4, "create_refund_requests"), (5, "create_refund_decisions"), (6, "add_refund_execution"), (7, "harden_refund_execution"), (8, "create_refund_executor_fencing_tokens"), (9, "add_refund_request_kind")],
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

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9], applied.Select(migration => migration.Version));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9], (await ReadJournalAsync(schema.DataSource)).Select(row => row.Version));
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
