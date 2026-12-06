using Npgsql;

namespace SupportPilot.Marketplace.Tests;

/// <summary>
/// The writer's and the ledger reader's checks that run before any connection is opened. The data source points at a
/// port nothing listens on: a call that reached the database would fail with an <see cref="NpgsqlException"/> instead.
/// </summary>
public sealed class PostgresRefundLedgerWriterTests : IDisposable
{
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=none;Username=nobody;Password=none;Timeout=1";

    private readonly NpgsqlDataSource _dataSource = NpgsqlDataSource.Create(Unreachable);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PaymentRefund Valid() => new("acme", "key-1", "ord-1001", "usr-1001", ["pay-1001"], 450.00m, "USD");

    public void Dispose() => _dataSource.Dispose();

    private PostgresRefundLedgerWriter Writer() => new(_dataSource, MarketplaceSeed.LoadEmbedded());

    public static TheoryData<PaymentRefund> BlankFields() => new()
    {
        Valid() with { TenantId = null! },
        Valid() with { TenantId = "" },
        Valid() with { TenantId = " " },
        Valid() with { IdempotencyKey = null! },
        Valid() with { IdempotencyKey = "\t" },
        Valid() with { OrderId = "" },
        Valid() with { RequesterId = " " },
    };

    [Theory]
    [MemberData(nameof(BlankFields))]
    public async Task Refund_BlankField_ThrowsArgumentException(PaymentRefund refund)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Writer().RefundPaymentsAsync(refund, Ct));
    }

    [Fact]
    public async Task Refund_Null_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Writer().RefundPaymentsAsync(null!, Ct));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public async Task Refund_FencingTokenNotPositive_ThrowsArgumentOutOfRange(long token)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Writer().RefundPaymentsAsync(Valid() with { FencingToken = token }, Ct));
    }

    [Fact]
    public async Task Refund_AlreadyCancelled_ThrowsWithoutConnecting()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var call = Writer().RefundPaymentsAsync(Valid() with { FencingToken = 1 }, cancellation.Token);

        Assert.True(call.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task Refund_UnreachableDatabase_Throws()
    {
        // The control case: a valid call does try to connect, and the failure propagates.
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => Writer().RefundPaymentsAsync(Valid(), Ct));
    }

    [Fact]
    public void Writer_IsSharedNotProcessLocal()
    {
        Assert.IsNotAssignableFrom<IProcessLocalRefundWriter>(Writer());
    }

    [Fact]
    public void Constructor_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new PostgresRefundLedgerWriter(null!, MarketplaceSeed.LoadEmbedded()));
        Assert.Throws<ArgumentNullException>(() => new PostgresRefundLedgerWriter(_dataSource, null!));
        Assert.Throws<ArgumentNullException>(() => new PostgresRefundLedger(null!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Ledger_BlankTenant_ThrowsWithoutConnecting(string? tenantId)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => new PostgresRefundLedger(_dataSource).GetRefundedAmountsAsync(tenantId!, ["pay-1001"], Ct));
    }

    [Fact]
    public async Task Ledger_NullPaymentIds_ThrowsWithoutConnecting()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => new PostgresRefundLedger(_dataSource).GetRefundedAmountsAsync("acme", null!, Ct));
    }

    [Fact]
    public async Task Ledger_NoPaymentIds_ReturnsEmptyWithoutConnecting()
    {
        Assert.Empty(await new PostgresRefundLedger(_dataSource).GetRefundedAmountsAsync("acme", [], Ct));
    }

    [Fact]
    public async Task Ledger_AlreadyCancelled_ThrowsWithoutConnecting()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new PostgresRefundLedger(_dataSource).GetRefundedAmountsAsync("acme", ["pay-1001"], cancellation.Token));
    }
}
