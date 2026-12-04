using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using SupportPilot.Database;
using SupportPilot.Gateway.Refunds.Execution;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Refunds;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// Opt-in tests of <see cref="PostgresRefundExecutionStore"/> and migration 0006 against the real PostgreSQL from
/// infra/docker-compose.yml, like <c>RefundRequestStoreIntegrationTests</c>: run with SUPPORTPILOT_INTEGRATION_TESTS=1,
/// override the connection string with ConnectionStrings__Postgres. Each test works in a temporary schema that it drops
/// afterwards.
/// </summary>
public class RefundExecutionStoreIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";
    private const string DefaultPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";
    private const string Answer = "Your refund of 450.00 USD for order ord-1001 has been issued.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migration_ExecutedAndFailedNeedExecutedAtAndKnownFailureReason()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var decided = Utc();

        // Accepted: Executed with executed_at, Failed with executed_at and a known code, Approved with neither.
        await InsertAsync(schema.DataSource, "acme", ticket, "Executed", decided, executedAt: Utc());
        await InsertAsync(schema.DataSource, "acme", ticket, "Failed", decided, executedAt: Utc(), failureReason: "payment_not_refundable");
        foreach (var code in RefundFailureCodes.All)
        {
            await InsertAsync(schema.DataSource, "acme", ticket, "Failed", decided, executedAt: Utc(), failureReason: code);
        }

        await InsertAsync(schema.DataSource, "acme", ticket, "Approved", decided);

        // Rejected: every other combination.
        (string Status, bool ExecutedAt, string? FailureReason)[] invalid =
        [
            ("Executed", false, null),
            ("Failed", false, "payment_not_refundable"),
            ("Failed", true, null),
            ("Failed", true, "bogus_code"),
            ("Failed", true, "Payment_Not_Refundable"),
            ("Executed", true, "payment_not_refundable"),
            ("Approved", true, null),
            ("Approved", false, "payment_not_refundable"),
            ("Rejected", true, null),
            ("Done", true, null),
        ];
        foreach (var (status, executedAt, failureReason) in invalid)
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(
                schema.DataSource, "acme", ticket, status, decided, executedAt: executedAt ? Utc() : null, failureReason: failureReason));
            Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
        }

        // An Executed or Failed row keeps its decision: decided_at and decided_by are still required.
        var undecided = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(
            schema.DataSource, "acme", ticket, "Executed", decided: null, executedAt: Utc()));
        Assert.Equal(PostgresErrorCodes.CheckViolation, undecided.SqlState);

        // Re-running the migration's SQL keeps every constraint working.
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[5].Sql);
        await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(schema.DataSource, "acme", ticket, "Executed", decided));
    }

    [Fact]
    public async Task ListApproved_AllTenantsOldestDecisionFirst()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var acmeTicket = await AddTicketAsync(schema.DataSource, "acme");
        var globexTicket = await AddTicketAsync(schema.DataSource, "globex");
        var start = Utc();

        var newest = await InsertAsync(schema.DataSource, "acme", acmeTicket, "Approved", start.AddMinutes(3));
        var oldest = await InsertAsync(schema.DataSource, "globex", globexTicket, "Approved", start.AddMinutes(1));
        var middle = await InsertAsync(schema.DataSource, "acme", acmeTicket, "Approved", start.AddMinutes(2));
        await InsertAsync(schema.DataSource, "acme", acmeTicket, "Rejected", start);
        await InsertAsync(schema.DataSource, "acme", acmeTicket, "Executed", start, executedAt: start);
        await InsertAsync(schema.DataSource, "acme", acmeTicket, "Pending", decided: null);

        var store = new PostgresRefundExecutionStore(schema.DataSource);

        Assert.Equal(
            [new(oldest, "globex"), new(middle, "acme"), new(newest, "acme")],
            await store.ListApprovedAsync(10, Ct));
        Assert.Equal([new ApprovedRefundKey(oldest, "globex")], await store.ListApprovedAsync(1, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListApprovedAsync(0, Ct));
    }

    [Fact]
    public async Task Execute_Executed_UpdatesRequestAndTicketTogether()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var executedAt = Utc();
        ApprovedRefund? seen = null;

        var result = await store.ExecuteAsync(id, "acme", (refund, _) =>
        {
            seen = refund;
            return Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Executed, null, executedAt, Answer));
        }, Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Executed), result);
        Assert.NotNull(seen);
        Assert.Equal(
            (id, "acme", ticket, "usr-1001", "ord-1001", 450.00m, "USD"),
            (seen.Id, seen.TenantId, seen.TicketId, seen.RequesterId, seen.OrderId, seen.Amount, seen.Currency));
        Assert.Equal(["pay-1", "pay-2"], seen.PaymentIds);
        Assert.Equal(("Executed", executedAt, null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal((Answer, executedAt), await ReadTicketAsync(schema.DataSource, ticket));

        // Executed once: a second run finds it no longer Approved and never calls back.
        var again = await store.ExecuteAsync(id, "acme", (_, _) => throw new InvalidOperationException("must not be called"), Ct);
        Assert.Equal(new RefundExecutionStoreResult.NotApproved(RefundRequestStatus.Executed), again);
    }

    [Fact]
    public async Task Execute_Failed_RecordsFailureReason()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var executedAt = Utc();
        const string failedAnswer = "Your refund for order ord-1001 could not be issued. A human support agent will follow up.";

        var result = await new PostgresRefundExecutionStore(schema.DataSource).ExecuteAsync(id, "acme", (_, _) =>
            Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Failed, "amount_mismatch", executedAt, failedAnswer)), Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Failed), result);
        Assert.Equal(("Failed", executedAt, "amount_mismatch"), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal((failedAnswer, executedAt), await ReadTicketAsync(schema.DataSource, ticket));
    }

    [Fact]
    public async Task Execute_CallbackThrows_RollsBackBoth()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ExecuteAsync(id, "acme", (_, _) => throw new InvalidOperationException("backend down"), Ct));
        // An invalid record is refused before anything is written.
        await Assert.ThrowsAsync<ArgumentException>(() => store.ExecuteAsync(id, "acme", (_, _) =>
            Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Failed, "bogus_code", Utc(), Answer)), Ct));
        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ExecuteAsync(id, "acme", async (_, token) =>
        {
            await cancelled.CancelAsync();
            token.ThrowIfCancellationRequested();
            return new RefundExecutionRecord(RefundRequestStatus.Executed, null, Utc(), Answer);
        }, cancelled.Token));

        Assert.Equal(("Approved", null, null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal((null, null), await ReadTicketAsync(schema.DataSource, ticket));
        Assert.Equal([new ApprovedRefundKey(id, "acme")], await store.ListApprovedAsync(10, Ct));
    }

    [Fact]
    public async Task Execute_ConcurrentOnSameRow_SecondIsSkipped()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executedAt = Utc();

        var first = store.ExecuteAsync(id, "acme", async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
            return new RefundExecutionRecord(RefundRequestStatus.Executed, null, executedAt, Answer);
        }, Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var calledSecond = false;
        var second = await store.ExecuteAsync(id, "acme", (_, _) =>
        {
            calledSecond = true;
            return Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Executed, null, executedAt, Answer));
        }, Ct);
        release.SetResult();

        Assert.Equal(new RefundExecutionStoreResult.Skipped(), second);
        Assert.False(calledSecond);
        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Executed), await first);
        Assert.Equal(("Executed", executedAt, null), await ReadRequestAsync(schema.DataSource, id));
    }

    [Fact]
    public async Task Execute_OtherTenantUnknownOrNotApproved_NeverCallsBack()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var approved = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var pending = await InsertAsync(schema.DataSource, "acme", ticket, "Pending", decided: null);
        var rejected = await InsertAsync(schema.DataSource, "acme", ticket, "Rejected", Utc());
        var failed = await InsertAsync(schema.DataSource, "acme", ticket, "Failed", Utc(), executedAt: Utc(), failureReason: "not_client");
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        Func<ApprovedRefund, CancellationToken, Task<RefundExecutionRecord>> mustNotRun =
            (_, _) => throw new InvalidOperationException("must not be called");

        Assert.Equal(new RefundExecutionStoreResult.Skipped(), await store.ExecuteAsync(approved, "globex", mustNotRun, Ct));
        Assert.Equal(new RefundExecutionStoreResult.Skipped(), await store.ExecuteAsync(Guid.CreateVersion7(), "acme", mustNotRun, Ct));
        Assert.Equal(new RefundExecutionStoreResult.NotApproved(RefundRequestStatus.Pending), await store.ExecuteAsync(pending, "acme", mustNotRun, Ct));
        Assert.Equal(new RefundExecutionStoreResult.NotApproved(RefundRequestStatus.Rejected), await store.ExecuteAsync(rejected, "acme", mustNotRun, Ct));
        Assert.Equal(new RefundExecutionStoreResult.NotApproved(RefundRequestStatus.Failed), await store.ExecuteAsync(failed, "acme", mustNotRun, Ct));
        Assert.Equal(("Approved", null, null), await ReadRequestAsync(schema.DataSource, approved));
    }

    private static async Task<(string Status, DateTimeOffset? ExecutedAt, string? FailureReason)> ReadRequestAsync(
        NpgsqlDataSource dataSource, Guid id)
    {
        await using var command = dataSource.CreateCommand("SELECT status, executed_at, failure_reason FROM refund_requests WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (
            reader.GetString(0),
            await reader.IsDBNullAsync(1, Ct) ? null : reader.GetFieldValue<DateTimeOffset>(1),
            await reader.IsDBNullAsync(2, Ct) ? null : reader.GetString(2));
    }

    private static async Task<(string? Answer, DateTimeOffset? AnsweredAt)> ReadTicketAsync(NpgsqlDataSource dataSource, Guid id)
    {
        await using var command = dataSource.CreateCommand("SELECT answer, answered_at FROM tickets WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (
            await reader.IsDBNullAsync(0, Ct) ? null : reader.GetString(0),
            await reader.IsDBNullAsync(1, Ct) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    private static Task<IReadOnlyList<Migration>> MigrateAsync(NpgsqlDataSource dataSource) =>
        new PostgresMigrationRunner(dataSource, MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
            .MigrateAsync(Ct);

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static void SkipUnlessOptedIn() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);

    // PostgreSQL stores microseconds: truncate so read-backs compare equal.
    private static DateTimeOffset Utc()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Ticks - now.Ticks % 10, TimeSpan.Zero);
    }

    private static async Task<Guid> AddTicketAsync(NpgsqlDataSource dataSource, string tenantId)
    {
        var ticket = new Ticket(Guid.CreateVersion7(), tenantId, "usr-1001", "Refund please", "The logo is wrong.", TicketStatus.Pending, Utc());
        await new PostgresTicketStore(dataSource).AddAsync(ticket, Ct);
        return ticket.Id;
    }

    /// <summary>A request for ord-1001 (pay-1, pay-2, 450.00 USD); decided by "jane" at <paramref name="decided"/> unless it is null.</summary>
    private static async Task<Guid> InsertAsync(
        NpgsqlDataSource dataSource,
        string tenantId,
        Guid ticketId,
        string status,
        DateTimeOffset? decided,
        DateTimeOffset? executedAt = null,
        string? failureReason = null)
    {
        var id = Guid.CreateVersion7();
        await using var command = dataSource.CreateCommand("""
            INSERT INTO refund_requests
                (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at,
                 decided_at, decided_by, executed_at, failure_reason)
            VALUES ($1, $2, $3, 'usr-1001', 'ord-1001', ARRAY['pay-1', 'pay-2'], 450.00, 'USD', 'Wrong logo', $4, now(),
                 $5, $6, $7, $8)
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = status });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)decided ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = decided is null ? DBNull.Value : (object)"jane", NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)executedAt ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)failureReason ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(Ct);
        return id;
    }

    private sealed class TempSchema : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _admin;
        private readonly string _name;

        private TempSchema(NpgsqlDataSource admin, string name, NpgsqlDataSource dataSource)
        {
            _admin = admin;
            _name = name;
            DataSource = dataSource;
        }

        public NpgsqlDataSource DataSource { get; }

        public static async Task<TempSchema> CreateAsync()
        {
            var value = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
            var connectionString = string.IsNullOrWhiteSpace(value) ? DefaultPostgres : value;
            var admin = NpgsqlDataSource.Create(connectionString);
            var name = $"refund_exec_test_{Guid.NewGuid():N}";
            await using (var create = admin.CreateCommand($"CREATE SCHEMA {name}"))
            {
                await create.ExecuteNonQueryAsync(Ct);
            }

            var builder = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = name };
            return new TempSchema(admin, name, NpgsqlDataSource.Create(builder.ConnectionString));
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
    }
}
