using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SupportPilot.Database;

namespace SupportPilot.Marketplace.Tests;

/// <summary>
/// Opt-in tests against the real PostgreSQL from infra/docker-compose.yml. Run with SUPPORTPILOT_INTEGRATION_TESTS=1.
/// The connection string is ConnectionStrings__Postgres if set, otherwise the compose default on POSTGRES_PORT (default
/// 5432). Each test applies the migrations in its own temporary schema (through the connection's search_path) and drops
/// it afterwards. Every writer and reader gets its own data source, as separate processes would.
/// </summary>
public class PostgresRefundLedgerIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";

    private static readonly MarketplaceData Seed = MarketplaceSeed.LoadEmbedded();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // acme ord-1001: usr-1001 is the client, pay-1001 is OnHold, 450.00 USD.
    private static PaymentRefund Acme(string key, decimal amount = 450.00m, long? fencingToken = null, string requesterId = "usr-1001") =>
        new("acme", key, "ord-1001", requesterId, ["pay-1001"], amount, "USD", fencingToken);

    [Fact]
    public async Task SharedAcrossInstances()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var seedPayment = await new InMemoryMarketplace(Seed).GetPaymentAsync("acme", "pay-1001", Ct);

        await using (var gateway = schema.NewWriter())
        {
            Assert.Equal(
                new PaymentRefundResult.Refunded(["pay-1001"], 200.00m, "USD", Replayed: false),
                await gateway.Writer.RefundPaymentsAsync(Acme("k-1", 200.00m), Ct),
                RefundedComparer);
        }

        // The McpServer's view: a reader built on its own data source sees the partial refund.
        await using (var mcp = schema.NewReader())
        {
            Assert.Equal(seedPayment! with { RefundedAmount = 200.00m }, await mcp.Reader.GetPaymentAsync("acme", "pay-1001", Ct));
            Assert.Equal(OrderStatus.Delivered, (await mcp.Reader.GetOrderAsync("acme", "ord-1001", Ct))?.Status);
            // globex has a pay-1001 of its own: untouched.
            Assert.Equal(0m, (await mcp.Reader.GetPaymentAsync("globex", "pay-1001", Ct))?.RefundedAmount);
        }

        // A restart: a new writer refunds the rest from the ledger, not from the seed, and no more.
        await using (var restarted = schema.NewWriter())
        {
            Assert.Equal(
                new PaymentRefundResult.Refused(PaymentRefundRefusal.AmountMismatch),
                await restarted.Writer.RefundPaymentsAsync(Acme("k-2", 250.01m), Ct));
            Assert.Equal(
                new PaymentRefundResult.Refunded(["pay-1001"], 250.00m, "USD", Replayed: false),
                await restarted.Writer.RefundPaymentsAsync(Acme("k-3", 250.00m), Ct),
                RefundedComparer);
        }

        await using (var mcp = schema.NewReader())
        {
            Assert.Equal(
                seedPayment! with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, RefundedAmount = 450.00m },
                await mcp.Reader.GetPaymentAsync("acme", "pay-1001", Ct));
            Assert.Equal(OrderStatus.Cancelled, (await mcp.Reader.GetOrderAsync("acme", "ord-1001", Ct))?.Status);
        }

        Assert.Equal(["acme/pay-1001=450.00"], await LedgerRowsAsync(schema));
        Assert.Equal(["acme/k-1 ord-1001 usr-1001 [pay-1001] 200.00 USD HeldFunds", "acme/k-3 ord-1001 usr-1001 [pay-1001] 250.00 USD HeldFunds"], await RecordRowsAsync(schema));
    }

    [Fact]
    public async Task FullRefund_CancelsOrder()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using var gateway = schema.NewWriter();
        var clawback = new PaymentRefund("acme", "claw-1", "ord-1008", "usr-1003", ["pay-1008"], 250.00m, "EUR", Kind: PaymentRefundKind.Clawback);

        var result = await gateway.Writer.RefundPaymentsAsync(clawback, Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["pay-1008"], 250.00m, "EUR", Replayed: false), result, RefundedComparer);
        await using var mcp = schema.NewReader();
        var payment = await mcp.Reader.GetPaymentAsync("acme", "pay-1008", Ct);
        Assert.Equal((PaymentStatus.Refunded, 250.00m, (DateTimeOffset?)null), (payment?.Status, payment?.RefundedAmount, payment?.ReleasedAt));
        Assert.Equal(OrderStatus.Cancelled, (await mcp.Reader.GetOrderAsync("acme", "ord-1008", Ct))?.Status);
        Assert.Equal(
            OrderStatus.Cancelled,
            Assert.Single((await mcp.Reader.GetUserHistoryAsync("acme", "usr-1003", Ct))!.Orders, order => order.Id == "ord-1008").Status);
        Assert.Equal(["acme/pay-1008=250.00"], await LedgerRowsAsync(schema));
        Assert.Equal(["acme/claw-1 ord-1008 usr-1003 [pay-1008] 250.00 EUR Clawback"], await RecordRowsAsync(schema));

        // A cancelled order cannot be refunded again, by this writer or another.
        await using var other = schema.NewWriter();
        Assert.Equal(
            new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable),
            await other.Writer.RefundPaymentsAsync(clawback with { IdempotencyKey = "claw-2" }, Ct));
    }

    public static TheoryData<PaymentRefund, PaymentRefundRefusal> Refusals() => new()
    {
        { Acme("r", 0m), PaymentRefundRefusal.InvalidRequest },
        { Acme("r") with { PaymentIds = [] }, PaymentRefundRefusal.InvalidRequest },
        { Acme("r") with { TenantId = "initech" }, PaymentRefundRefusal.OrderNotFound },
        { Acme("r") with { OrderId = "ord-9999" }, PaymentRefundRefusal.OrderNotFound },
        { Acme("r", requesterId: "usr-2001"), PaymentRefundRefusal.NotClient },
        // ord-1002 is Completed.
        { new PaymentRefund("acme", "r", "ord-1002", "usr-1001", ["pay-1002"], 200.00m, "USD"), PaymentRefundRefusal.OrderNotRefundable },
        { Acme("r") with { PaymentIds = ["pay-1001", "pay-1002"] }, PaymentRefundRefusal.PaymentNotRefundable },
        { Acme("r") with { PaymentIds = ["pay-404"] }, PaymentRefundRefusal.PaymentNotRefundable },
        { Acme("r") with { Currency = "EUR" }, PaymentRefundRefusal.CurrencyMismatch },
        { Acme("r", 450.01m), PaymentRefundRefusal.AmountMismatch },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Refusal_ChangesNothing(PaymentRefund refund, PaymentRefundRefusal expected)
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using var gateway = schema.NewWriter();
        // An earlier partial refund, so there is a ledger row and a record to keep.
        await gateway.Writer.RefundPaymentsAsync(Acme("earlier", 50.00m), Ct);
        var ledger = await LedgerRowsAsync(schema);
        var records = await RecordRowsAsync(schema);

        Assert.Equal(new PaymentRefundResult.Refused(expected), await gateway.Writer.RefundPaymentsAsync(refund, Ct));

        Assert.Equal(ledger, await LedgerRowsAsync(schema));
        Assert.Equal(records, await RecordRowsAsync(schema));
        // Refusals are not remembered: the same call is refused again, not replayed.
        await using var other = schema.NewWriter();
        Assert.Equal(new PaymentRefundResult.Refused(expected), await other.Writer.RefundPaymentsAsync(refund, Ct));
    }

    [Fact]
    public async Task Replay_AcrossInstances()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using (var first = schema.NewWriter())
        {
            await first.Writer.RefundPaymentsAsync(Acme("same-key", 100.00m), Ct);
        }

        var ledger = await LedgerRowsAsync(schema);
        var records = await RecordRowsAsync(schema);
        await using var second = schema.NewWriter();

        Assert.Equal(
            new PaymentRefundResult.Refunded(["pay-1001"], 100.00m, "USD", Replayed: true),
            await second.Writer.RefundPaymentsAsync(Acme("same-key", 100.00m), Ct),
            RefundedComparer);
        Assert.Equal(ledger, await LedgerRowsAsync(schema));

        Assert.Equal(
            new PaymentRefundResult.Refused(PaymentRefundRefusal.IdempotencyConflict),
            await second.Writer.RefundPaymentsAsync(Acme("same-key", 150.00m), Ct));
        Assert.Equal(
            new PaymentRefundResult.Refused(PaymentRefundRefusal.IdempotencyConflict),
            await second.Writer.RefundPaymentsAsync(Acme("same-key", 100.00m) with { Kind = PaymentRefundKind.Clawback }, Ct));
        Assert.Equal(ledger, await LedgerRowsAsync(schema));
        Assert.Equal(records, await RecordRowsAsync(schema));

        // The key is per tenant: globex may use it for its own refund.
        Assert.IsType<PaymentRefundResult.Refunded>(await second.Writer.RefundPaymentsAsync(
            new PaymentRefund("globex", "same-key", "ord-1002", "usr-1002", ["pay-1002"], 950.00m, "USD"), Ct));
    }

    [Fact]
    public async Task Concurrent_NeverOverRefunds()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var writers = Enumerable.Range(0, 5).Select(_ => schema.NewWriter()).ToArray();
        try
        {
            // Five instances refund 100.00 each of the 450.00 at once: four fit, the fifth does not.
            var results = await Task.WhenAll(writers.Select((writer, index) =>
                Task.Run(() => writer.Writer.RefundPaymentsAsync(Acme($"c-{index}", 100.00m), Ct), Ct)));

            Assert.Equal(4, results.Count(result => result is PaymentRefundResult.Refunded { Replayed: false }));
            Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.AmountMismatch), Assert.Single(results, result => result is PaymentRefundResult.Refused));
            Assert.Equal(["acme/pay-1001=400.00"], await LedgerRowsAsync(schema));
            Assert.Equal(4, (await RecordRowsAsync(schema)).Count);
        }
        finally
        {
            foreach (var writer in writers)
            {
                await writer.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Concurrent_FullRefundsOfTheSamePayment_OnlyOneSucceeds()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using var a = schema.NewWriter();
        await using var b = schema.NewWriter();

        var results = await Task.WhenAll(
            Task.Run(() => a.Writer.RefundPaymentsAsync(Acme("a", 450.00m), Ct), Ct),
            Task.Run(() => b.Writer.RefundPaymentsAsync(Acme("b", 450.00m), Ct), Ct));

        Assert.Single(results, result => result is PaymentRefundResult.Refunded);
        // The loser saw the payment Refunded and the order Cancelled.
        Assert.Equal(
            new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable),
            Assert.Single(results, result => result is PaymentRefundResult.Refused));
        Assert.Equal(["acme/pay-1001=450.00"], await LedgerRowsAsync(schema));
    }

    [Fact]
    public async Task Fencing_LowerOrMissingTokenIsFencedAcrossInstances()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using (var holder = schema.NewWriter())
        {
            Assert.IsType<PaymentRefundResult.Refunded>(await holder.Writer.RefundPaymentsAsync(Acme("f-1", 100.00m, fencingToken: 5), Ct));
        }

        var ledger = await LedgerRowsAsync(schema);
        var records = await RecordRowsAsync(schema);
        await using var stale = schema.NewWriter();

        Assert.IsType<PaymentRefundResult.Fenced>(await stale.Writer.RefundPaymentsAsync(Acme("f-2", 100.00m, fencingToken: 4), Ct));
        Assert.IsType<PaymentRefundResult.Fenced>(await stale.Writer.RefundPaymentsAsync(Acme("f-3", 100.00m), Ct));
        // A fenced call does not replay either.
        Assert.IsType<PaymentRefundResult.Fenced>(await stale.Writer.RefundPaymentsAsync(Acme("f-1", 100.00m, fencingToken: 4), Ct));
        Assert.Equal(ledger, await LedgerRowsAsync(schema));
        Assert.Equal(records, await RecordRowsAsync(schema));
        Assert.Equal(5L, await HighestTokenAsync(schema));

        // An equal token is accepted: one holder makes many calls.
        Assert.IsType<PaymentRefundResult.Refunded>(await stale.Writer.RefundPaymentsAsync(Acme("f-4", 100.00m, fencingToken: 5), Ct));
        Assert.Equal(5L, await HighestTokenAsync(schema));
    }

    [Fact]
    public async Task Fencing_RefusedCallStillRaisesTheToken()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using (var holder = schema.NewWriter())
        {
            Assert.Equal(
                new PaymentRefundResult.Refused(PaymentRefundRefusal.NotClient),
                await holder.Writer.RefundPaymentsAsync(Acme("n-1", fencingToken: 7, requesterId: "usr-2001"), Ct));
        }

        Assert.Equal(7L, await HighestTokenAsync(schema));
        Assert.Empty(await LedgerRowsAsync(schema));
        Assert.Empty(await RecordRowsAsync(schema));

        await using var older = schema.NewWriter();
        Assert.IsType<PaymentRefundResult.Fenced>(await older.Writer.RefundPaymentsAsync(Acme("n-2", fencingToken: 6), Ct));
        Assert.Empty(await LedgerRowsAsync(schema));

        // A higher token raises it again.
        Assert.IsType<PaymentRefundResult.Refunded>(await older.Writer.RefundPaymentsAsync(Acme("n-3", fencingToken: 9), Ct));
        Assert.Equal(9L, await HighestTokenAsync(schema));
    }

    [Fact]
    public async Task Fencing_NoTokenEverSeen_CallsWithoutATokenAreAccepted()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using var writer = schema.NewWriter();

        Assert.IsType<PaymentRefundResult.Refunded>(await writer.Writer.RefundPaymentsAsync(Acme("t-1", 100.00m), Ct));
        Assert.IsType<PaymentRefundResult.Refunded>(await writer.Writer.RefundPaymentsAsync(Acme("t-2", 100.00m), Ct));
        Assert.Null(await HighestTokenAsync(schema));
    }

    [Fact]
    public async Task ReaderRole_LoginReadsOnlyTheLedgerAndCannotWriteOrCreate()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await using (var gateway = schema.NewWriter())
        {
            await gateway.Writer.RefundPaymentsAsync(Acme("k-1", 200.00m), Ct);
        }

        // A test-only login in the McpServer's role, dropped when the test ends.
        await using var login = await schema.CreateReaderLoginAsync();
        var seedPayment = await new InMemoryMarketplace(Seed).GetPaymentAsync("acme", "pay-1001", Ct);

        // It reads the ledger through the McpServer's reader.
        Assert.Equal(
            new Dictionary<string, decimal> { ["pay-1001"] = 200.00m },
            await new PostgresRefundLedger(login.DataSource).GetRefundedAmountsAsync("acme", ["pay-1001", "pay-1002"], Ct));
        var marketplace = new LedgerMarketplace(Seed, new PostgresRefundLedger(login.DataSource));
        Assert.Equal(seedPayment! with { RefundedAmount = 200.00m }, await marketplace.GetPaymentAsync("acme", "pay-1001", Ct));

        // It cannot change the ledger, read any other table, refund through the writer or create a table.
        string[] denied =
        [
            "INSERT INTO marketplace_payment_refunds VALUES ('acme', 'pay-1002', 1.00, now())",
            "UPDATE marketplace_payment_refunds SET refunded_amount = 1.00",
            "DELETE FROM marketplace_payment_refunds",
            "SELECT count(*) FROM tickets",
            "SELECT count(*) FROM refund_requests",
            "SELECT count(*) FROM marketplace_refund_records",
            "SELECT count(*) FROM marketplace_refund_fencing",
            "CREATE TABLE public.mkt_reader_probe (id int)",
            "CREATE TABLE mkt_reader_probe (id int)",
        ];
        foreach (var sql in denied)
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(login.DataSource, sql));
            Assert.True(exception.SqlState == PostgresErrorCodes.InsufficientPrivilege, $"{sql}: {exception.SqlState}");
        }

        var writerException = await Assert.ThrowsAsync<PostgresException>(
            () => new PostgresRefundLedgerWriter(login.DataSource, Seed).RefundPaymentsAsync(Acme("k-2", 100.00m), Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, writerException.SqlState);

        Assert.Equal(["acme/pay-1001=200.00"], await LedgerRowsAsync(schema));
        Assert.Equal(["acme/k-1 ord-1001 usr-1001 [pay-1001] 200.00 USD HeldFunds"], await RecordRowsAsync(schema));
    }

    private static void SkipUnlessOptedIn() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);

    private static async Task<List<string>> LedgerRowsAsync(TempSchema schema)
    {
        await using var command = schema.DataSource.CreateCommand(
            "SELECT tenant_id, payment_id, refunded_amount FROM marketplace_payment_refunds ORDER BY tenant_id, payment_id");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(FormattableString.Invariant($"{reader.GetString(0)}/{reader.GetString(1)}={reader.GetDecimal(2):0.00}"));
        }

        return rows;
    }

    private static async Task<List<string>> RecordRowsAsync(TempSchema schema)
    {
        await using var command = schema.DataSource.CreateCommand("""
            SELECT tenant_id, idempotency_key, order_id, requester_id, payment_ids, amount, currency, kind
            FROM marketplace_refund_records ORDER BY tenant_id, idempotency_key
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(FormattableString.Invariant(
                $"{reader.GetString(0)}/{reader.GetString(1)} {reader.GetString(2)} {reader.GetString(3)} [{string.Join(",", reader.GetFieldValue<string[]>(4))}] {reader.GetDecimal(5):0.00} {reader.GetString(6)} {reader.GetString(7)}"));
        }

        return rows;
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<long?> HighestTokenAsync(TempSchema schema)
    {
        await using var command = schema.DataSource.CreateCommand("SELECT highest_token FROM marketplace_refund_fencing WHERE id = 1");
        var value = await command.ExecuteScalarAsync(Ct);
        return value is DBNull ? null : (long?)value;
    }

    private static readonly IEqualityComparer<PaymentRefundResult> RefundedComparer = EqualityComparer<PaymentRefundResult>.Create(
        (x, y) => x is PaymentRefundResult.Refunded a && y is PaymentRefundResult.Refunded b
            ? a.PaymentIds.SequenceEqual(b.PaymentIds) && a.Amount == b.Amount && a.Currency == b.Currency && a.Replayed == b.Replayed
            : Equals(x, y),
        result => result.GetType().GetHashCode());

    /// <summary>A writer or reader with its own data source, as in another process.</summary>
    private sealed class Instance(NpgsqlDataSource dataSource) : IAsyncDisposable
    {
        public PostgresRefundLedgerWriter Writer { get; } = new(dataSource, Seed);

        public LedgerMarketplace Reader { get; } = new(Seed, new PostgresRefundLedger(dataSource));

        public ValueTask DisposeAsync() => dataSource.DisposeAsync();
    }

    private sealed class TempSchema : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _admin;
        private readonly string _name;
        private readonly string _connectionString;

        private TempSchema(NpgsqlDataSource admin, string name, string connectionString)
        {
            _admin = admin;
            _name = name;
            _connectionString = connectionString;
            DataSource = NpgsqlDataSource.Create(connectionString);
        }

        public NpgsqlDataSource DataSource { get; }

        public Instance NewWriter() => new(NpgsqlDataSource.Create(_connectionString));

        public Instance NewReader() => new(NpgsqlDataSource.Create(_connectionString));

        /// <summary>Creates a login in <c>supportpilot_marketplace_reader</c> that resolves tables in this schema.</summary>
        public async Task<ReaderLogin> CreateReaderLoginAsync()
        {
            var role = $"mkt_reader_{Guid.NewGuid():N}";
            var password = Guid.NewGuid().ToString("N");
            await using (var create = _admin.CreateCommand(
                $"CREATE ROLE {role} LOGIN PASSWORD '{password}' IN ROLE supportpilot_marketplace_reader"))
            {
                await create.ExecuteNonQueryAsync(Ct);
            }

            var builder = new NpgsqlConnectionStringBuilder(_connectionString) { Username = role, Password = password };
            return new ReaderLogin(_admin, role, NpgsqlDataSource.Create(builder.ConnectionString));
        }

        public static async Task<TempSchema> CreateAsync()
        {
            var baseConnectionString = BaseConnectionString();
            var admin = NpgsqlDataSource.Create(baseConnectionString);
            var name = $"mkt_test_{Guid.NewGuid():N}";
            await using (var create = admin.CreateCommand($"CREATE SCHEMA {name}"))
            {
                await create.ExecuteNonQueryAsync(Ct);
            }

            var builder = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = name };
            var schema = new TempSchema(admin, name, builder.ConnectionString);
            await new PostgresMigrationRunner(schema.DataSource, MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
                .MigrateAsync(Ct);
            return schema;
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

    /// <summary>A test-only login in the reader role. Dropping it closes its connections, then drops the role.</summary>
    private sealed class ReaderLogin(NpgsqlDataSource admin, string role, NpgsqlDataSource dataSource) : IAsyncDisposable
    {
        public NpgsqlDataSource DataSource { get; } = dataSource;

        public async ValueTask DisposeAsync()
        {
            await DataSource.DisposeAsync();
            // DROP OWNED removes anything the role should never have been able to create.
            await using var drop = admin.CreateCommand($"DROP OWNED BY {role}; DROP ROLE IF EXISTS {role}");
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
