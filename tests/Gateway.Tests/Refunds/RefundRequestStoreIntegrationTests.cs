using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using SupportPilot.Database;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Refunds;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// Opt-in tests against the real PostgreSQL from infra/docker-compose.yml, in the same way as
/// <c>TicketInfrastructureIntegrationTests</c>: run with SUPPORTPILOT_INTEGRATION_TESTS=1, override the connection
/// string with ConnectionStrings__Postgres. Each test works in a temporary schema that it drops afterwards.
/// </summary>
public class RefundRequestStoreIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";
    private const string DefaultPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migration_EnforcesOnePendingPerOrderAndDecisionColumns()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");

        var first = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1001", "Pending", Utc());

        // A second Pending request for the same tenant and order breaks the partial unique index.
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1001", "Pending", Utc()));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

        // Another tenant's Pending request for the same order id is fine.
        var otherTicket = await AddTicketAsync(schema.DataSource, "globex");
        await InsertAsync(schema.DataSource, "globex", otherTicket, "ord-1001", "Pending", Utc());

        // Once the first is decided, a new Pending request for the order is allowed.
        var decided = await new PostgresRefundRequestStore(schema.DataSource)
            .DecideAsync(first, "acme", RefundRequestStatus.Rejected, "acme-approver", Utc(), Ct);
        Assert.IsType<RefundDecisionResult.Decided>(decided);
        await InsertAsync(schema.DataSource, "acme", ticket, "ord-1001", "Pending", Utc());

        // A decided row needs decided_at and decided_by; a Pending row must have neither.
        var undecided = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1002", "Approved", Utc()));
        Assert.Equal(PostgresErrorCodes.CheckViolation, undecided.SqlState);
        var pendingWithDecision = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1003", "Pending", Utc(), decidedAt: Utc(), decidedBy: "someone"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, pendingWithDecision.SqlState);

        // Status, amount and currency are checked; the ticket must exist.
        var unknownStatus = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1004", "Done", Utc(), decidedAt: Utc(), decidedBy: "someone"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, unknownStatus.SqlState);
        var zeroAmount = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1005", "Pending", Utc(), amount: 0m));
        Assert.Equal(PostgresErrorCodes.CheckViolation, zeroAmount.SqlState);
        var badCurrency = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1006", "Pending", Utc(), currency: "usd"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, badCurrency.SqlState);
        var noTicket = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", Guid.CreateVersion7(), "ord-1007", "Pending", Utc()));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, noTicket.SqlState);
    }

    [Fact]
    public async Task ListPending_ReturnsOwnTenantPendingOldestFirstUpToLimit()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var otherTicket = await AddTicketAsync(schema.DataSource, "globex");
        var start = Utc();

        var newer = await InsertAsync(schema.DataSource, "acme", ticket, "ord-2", "Pending", start.AddMinutes(2));
        var older = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", start.AddMinutes(1));
        var newest = await InsertAsync(schema.DataSource, "acme", ticket, "ord-3", "Pending", start.AddMinutes(3));
        await InsertAsync(schema.DataSource, "acme", ticket, "ord-4", "Approved", start, decidedAt: start, decidedBy: "someone");
        await InsertAsync(schema.DataSource, "globex", otherTicket, "ord-1", "Pending", start);
        var store = new PostgresRefundRequestStore(schema.DataSource);

        var all = await store.ListPendingAsync("acme", 100, Ct);
        var limited = await store.ListPendingAsync("acme", 2, Ct);

        Assert.Equal([older, newer, newest], all.Select(request => request.Id));
        Assert.Equal([older, newer], limited.Select(request => request.Id));
        var first = all[0];
        Assert.Equal(ticket, first.TicketId);
        Assert.Equal("usr-1001", first.RequesterId);
        Assert.Equal("ord-1", first.OrderId);
        Assert.Equal(["pay-1", "pay-2"], first.PaymentIds);
        Assert.Equal(450.00m, first.Amount);
        Assert.Equal("USD", first.Currency);
        Assert.Equal("Wrong logo ✓", first.Reason);
        Assert.Equal(RefundRequestStatus.Pending, first.Status);
        Assert.Equal(start.AddMinutes(1), first.CreatedAt);
        Assert.Null(first.DecidedAt);
        Assert.Null(first.DecidedBy);
    }

    [Fact]
    public async Task Decide_ChangesOnlyAPendingRowOfTheTenant()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = new PostgresRefundRequestStore(schema.DataSource);
        var decidedAt = Utc();

        var otherTenant = await store.DecideAsync(id, "globex", RefundRequestStatus.Approved, "globex-approver", decidedAt, Ct);
        var unknown = await store.DecideAsync(Guid.CreateVersion7(), "acme", RefundRequestStatus.Approved, "acme-approver", decidedAt, Ct);
        var approved = await store.DecideAsync(id, "acme", RefundRequestStatus.Approved, "acme-approver", decidedAt, Ct);
        var again = await store.DecideAsync(id, "acme", RefundRequestStatus.Rejected, "acme-other", decidedAt.AddMinutes(1), Ct);

        Assert.IsType<RefundDecisionResult.NotFound>(otherTenant);
        Assert.IsType<RefundDecisionResult.NotFound>(unknown);
        var decided = Assert.IsType<RefundDecisionResult.Decided>(approved).Request;
        Assert.Equal((id, RefundRequestStatus.Approved, decidedAt, "acme-approver"), (decided.Id, decided.Status, decided.DecidedAt, decided.DecidedBy));
        Assert.Equal(RefundRequestStatus.Approved, Assert.IsType<RefundDecisionResult.AlreadyDecided>(again).Current);
        Assert.Empty(await store.ListPendingAsync("acme", 100, Ct));
    }

    [Fact]
    public async Task Decide_TwoConcurrentApprovals_ExactlyOneSucceeds()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = new PostgresRefundRequestStore(schema.DataSource);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => store.DecideAsync(id, "acme", RefundRequestStatus.Approved, $"approver-{i}", Utc(), Ct), Ct)));

        Assert.Single(results, result => result is RefundDecisionResult.Decided);
        Assert.Equal(7, results.Count(result => result is RefundDecisionResult.AlreadyDecided { Current: RefundRequestStatus.Approved }));
    }

    [Fact]
    public async Task Decide_Pending_ThrowsArgumentException()
    {
        // No database needed: the decision is checked before any command runs.
        await using var dataSource = NpgsqlDataSource.Create(DefaultPostgres);
        var store = new PostgresRefundRequestStore(dataSource);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.DecideAsync(Guid.CreateVersion7(), "acme", RefundRequestStatus.Pending, "acme-approver", DateTimeOffset.UtcNow, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.DecideAsync(Guid.CreateVersion7(), "acme", (RefundRequestStatus)42, "acme-approver", DateTimeOffset.UtcNow, Ct));
    }

    private static Task<IReadOnlyList<Migration>> MigrateAsync(NpgsqlDataSource dataSource) =>
        new PostgresMigrationRunner(dataSource, MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
            .MigrateAsync(Ct);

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

    private static async Task<Guid> InsertAsync(
        NpgsqlDataSource dataSource,
        string tenantId,
        Guid ticketId,
        string orderId,
        string status,
        DateTimeOffset createdAt,
        decimal amount = 450.00m,
        string currency = "USD",
        DateTimeOffset? decidedAt = null,
        string? decidedBy = null)
    {
        var id = Guid.CreateVersion7();
        await using var command = dataSource.CreateCommand("""
            INSERT INTO refund_requests
                (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, decided_at, decided_by)
            VALUES ($1, $2, $3, 'usr-1001', $4, ARRAY['pay-1', 'pay-2'], $5, $6, 'Wrong logo ✓', $7, $8, $9, $10)
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = orderId });
        command.Parameters.Add(new NpgsqlParameter<decimal> { TypedValue = amount });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = currency });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = status });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = createdAt });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)decidedAt ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)decidedBy ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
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
            var name = $"refund_test_{Guid.NewGuid():N}";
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
