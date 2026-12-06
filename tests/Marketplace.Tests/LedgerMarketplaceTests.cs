namespace SupportPilot.Marketplace.Tests;

public class LedgerMarketplaceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly MarketplaceData Seed = MarketplaceSeed.LoadEmbedded();

    // The same seed without a ledger: what every lookup returns when nothing was refunded.
    private static readonly InMemoryMarketplace SeedReader = new(Seed);

    private static (LedgerMarketplace Marketplace, FakeRefundLedger Ledger) Create(FakeRefundLedger? ledger = null, MarketplaceData? data = null)
    {
        ledger ??= new FakeRefundLedger();
        return (new LedgerMarketplace(data ?? Seed, ledger), ledger);
    }

    [Fact]
    public async Task EmptyLedger_ReadsLikeTheSeed()
    {
        var (marketplace, _) = Create();

        Assert.Equal(await SeedReader.GetPaymentAsync("acme", "pay-1001", Ct), await marketplace.GetPaymentAsync("acme", "pay-1001", Ct));
        Assert.Equal(await SeedReader.GetOrderAsync("acme", "ord-1001", Ct), await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        Assert.Equal(await SeedReader.GetOrderPaymentsAsync("acme", "ord-1001", Ct), await marketplace.GetOrderPaymentsAsync("acme", "ord-1001", Ct));
        Assert.Equal(await SeedReader.GetUserAsync("globex", "usr-1002", Ct), await marketplace.GetUserAsync("globex", "usr-1002", Ct));

        var expected = await SeedReader.GetUserHistoryAsync("acme", "usr-1001", Ct);
        var history = await marketplace.GetUserHistoryAsync("acme", "usr-1001", Ct);
        Assert.NotNull(history);
        Assert.Equal(expected!.User, history.User);
        Assert.Equal(expected.Orders, history.Orders);
        Assert.Equal(expected.Disputes, history.Disputes);
    }

    [Fact]
    public async Task Payment_PartlyRefunded_KeepsStatus()
    {
        var (marketplace, ledger) = Create(new FakeRefundLedger().Set("acme", "pay-1001", 200.00m));
        var seed = await SeedReader.GetPaymentAsync("acme", "pay-1001", Ct);

        var payment = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);

        Assert.Equal(seed! with { RefundedAmount = 200.00m }, payment);
        Assert.Equal(PaymentStatus.OnHold, payment!.Status);
        Assert.NotNull(payment.HoldReason);
        Assert.NotNull(payment.ExpectedReleaseAt);
        Assert.Equal(250.00m, payment.RemainingAmount);
        AssertSingleCall(ledger, "acme", "pay-1001");
    }

    [Fact]
    public async Task Payment_FullyRefunded_IsRefunded()
    {
        var (marketplace, _) = Create(new FakeRefundLedger().Set("acme", "pay-1001", 450.00m));
        var seed = await SeedReader.GetPaymentAsync("acme", "pay-1001", Ct);

        var payment = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);

        Assert.Equal(
            seed! with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, ReleasedAt = null, RefundedAmount = 450.00m },
            payment);
    }

    [Fact]
    public async Task Payment_ReleasedAndFullyRefunded_ClearsReleasedAt()
    {
        // A clawback of acme pay-1008 (Released, 250.00 EUR).
        var (marketplace, _) = Create(new FakeRefundLedger().Set("acme", "pay-1008", 250.00m));

        var payment = await marketplace.GetPaymentAsync("acme", "pay-1008", Ct);

        Assert.Equal(PaymentStatus.Refunded, payment?.Status);
        Assert.Null(payment!.ReleasedAt);
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("acme", "ord-1008", Ct))?.Status);
    }

    [Fact]
    public async Task OrderPayments_ApplyTheLedgerOldestFirst()
    {
        var data = MarketplaceSeed.Parse(SeedJson.Refunds);
        var (marketplace, ledger) = Create(new FakeRefundLedger().Set("r", "p-a", 10m).Set("r", "p-b", 5m), data);

        var payments = await marketplace.GetOrderPaymentsAsync("r", "o-two", Ct);

        Assert.Equal(["p-a", "p-b"], payments.Select(payment => payment.Id));
        Assert.Equal((PaymentStatus.Refunded, 10m), (payments[0].Status, payments[0].RefundedAmount));
        Assert.Equal((PaymentStatus.Pending, 5m), (payments[1].Status, payments[1].RefundedAmount));
        AssertSingleCall(ledger, "r", "p-a", "p-b");
        Assert.Throws<NotSupportedException>(() => ((IList<Payment>)payments).Add(payments[0]));
    }

    [Fact]
    public async Task Order_FullyRefundedByTheLedger_IsCancelled()
    {
        var (marketplace, ledger) = Create(new FakeRefundLedger().Set("acme", "pay-1001", 450.00m));
        var seed = await SeedReader.GetOrderAsync("acme", "ord-1001", Ct);

        Assert.Equal(seed! with { Status = OrderStatus.Cancelled }, await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        AssertSingleCall(ledger, "acme", "pay-1001");

        var history = await marketplace.GetUserHistoryAsync("acme", "usr-1001", Ct);
        Assert.Equal(OrderStatus.Cancelled, Assert.Single(history!.Orders, order => order.Id == "ord-1001").Status);
        // The other orders of the history keep their seed status.
        var seedHistory = await SeedReader.GetUserHistoryAsync("acme", "usr-1001", Ct);
        Assert.Equal(
            seedHistory!.Orders.Where(order => order.Id != "ord-1001"),
            history.Orders.Where(order => order.Id != "ord-1001"));
    }

    [Fact]
    public async Task Order_EveryPaymentRefundedAcrossTwoPayments_IsCancelled()
    {
        var data = MarketplaceSeed.Parse(SeedJson.Refunds);
        var (marketplace, _) = Create(new FakeRefundLedger().Set("r", "p-a", 10m).Set("r", "p-b", 20m), data);

        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("r", "o-two", Ct))?.Status);
        Assert.Equal(
            OrderStatus.Cancelled,
            Assert.Single((await marketplace.GetUserHistoryAsync("r", "c1", Ct))!.Orders, order => order.Id == "o-two").Status);
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(10, 19.99)]
    [InlineData(5, 20)]
    public async Task Order_PartlyRefunded_KeepsItsSeedStatus(decimal refundedA, decimal refundedB)
    {
        var data = MarketplaceSeed.Parse(SeedJson.Refunds);
        var ledger = new FakeRefundLedger().Set("r", "p-a", refundedA);
        if (refundedB > 0)
        {
            ledger.Set("r", "p-b", refundedB);
        }

        var (marketplace, _) = Create(ledger, data);

        Assert.Equal(OrderStatus.Delivered, (await marketplace.GetOrderAsync("r", "o-two", Ct))?.Status);
        Assert.Equal(
            OrderStatus.Delivered,
            Assert.Single((await marketplace.GetUserHistoryAsync("r", "f1", Ct))!.Orders, order => order.Id == "o-two").Status);
    }

    [Fact]
    public async Task Order_SeedCancelledWithoutLedgerRows_StaysAsSeeded()
    {
        // acme ord-1005 is Cancelled in the seed, with pay-1005 Refunded in the seed; ord-1002 is Completed.
        var (marketplace, _) = Create();

        Assert.Equal(await SeedReader.GetOrderAsync("acme", "ord-1005", Ct), await marketplace.GetOrderAsync("acme", "ord-1005", Ct));
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("acme", "ord-1005", Ct))?.Status);
        Assert.Equal(await SeedReader.GetPaymentAsync("acme", "pay-1005", Ct), await marketplace.GetPaymentAsync("acme", "pay-1005", Ct));
        Assert.Equal(OrderStatus.Completed, (await marketplace.GetOrderAsync("acme", "ord-1002", Ct))?.Status);
    }

    [Fact]
    public async Task Order_WithoutLedgerRows_KeepsEverySeedStatus()
    {
        // r o-completed is Completed and o-cancelled Cancelled, each with a Pending payment: without a ledger row the
        // overlay changes neither.
        var data = MarketplaceSeed.Parse(SeedJson.Refunds);
        var (marketplace, _) = Create(data: data);

        Assert.Equal(OrderStatus.Completed, (await marketplace.GetOrderAsync("r", "o-completed", Ct))?.Status);
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("r", "o-cancelled", Ct))?.Status);
    }

    [Fact]
    public async Task Tenant_LedgerIsAskedOnlyForTheRequestedTenant()
    {
        // globex has a ledger row for its own pay-1001 and ord-1001; acme has the same ids and no row.
        var ledger = new FakeRefundLedger().Set("globex", "pay-1001", 1200.00m);
        var (marketplace, _) = Create(ledger);

        Assert.Equal(await SeedReader.GetPaymentAsync("acme", "pay-1001", Ct), await marketplace.GetPaymentAsync("acme", "pay-1001", Ct));
        Assert.Equal(await SeedReader.GetOrderAsync("acme", "ord-1001", Ct), await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        Assert.Equal(
            await SeedReader.GetOrderPaymentsAsync("acme", "ord-1001", Ct), await marketplace.GetOrderPaymentsAsync("acme", "ord-1001", Ct));
        var history = await marketplace.GetUserHistoryAsync("acme", "usr-1001", Ct);
        Assert.Equal((await SeedReader.GetUserHistoryAsync("acme", "usr-1001", Ct))!.Orders, history!.Orders);

        Assert.NotEmpty(ledger.Calls);
        Assert.All(ledger.Calls, call => Assert.Equal("acme", call.TenantId));
    }

    [Fact]
    public async Task Tenant_SameOrderIdInAnotherTenant_KeepsItsOwnLedger()
    {
        // Tenants r and s both have o-two with p-a and p-b: only r's rows change r's order.
        var data = MarketplaceSeed.Parse(SeedJson.Refunds);
        var ledger = new FakeRefundLedger().Set("s", "p-a", 10m).Set("s", "p-b", 20m);
        var (marketplace, _) = Create(ledger, data);

        Assert.Equal(OrderStatus.Delivered, (await marketplace.GetOrderAsync("r", "o-two", Ct))?.Status);
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("s", "o-two", Ct))?.Status);
        Assert.Equal([0m, 0m], (await marketplace.GetOrderPaymentsAsync("r", "o-two", Ct)).Select(payment => payment.RefundedAmount));
    }

    [Fact]
    public async Task Tenant_HistoryReadsTheLedgerOnceForEveryOrderPayment()
    {
        var (marketplace, ledger) = Create();

        await marketplace.GetUserHistoryAsync("acme", "usr-1001", Ct);

        // usr-1001 of acme has ord-1001, ord-1002 and ord-1005 (pay-1001, pay-1002, pay-1005).
        var call = Assert.Single(ledger.Calls);
        Assert.Equal("acme", call.TenantId);
        Assert.Equal(["pay-1001", "pay-1002", "pay-1005"], call.PaymentIds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Unknown_TenantOrIds_ReturnNullOrEmptyWithoutALedgerCall()
    {
        var (marketplace, ledger) = Create(new FakeRefundLedger().Set("globex", "pay-1001", 1.00m));

        Assert.Null(await marketplace.GetPaymentAsync("initech", "pay-1001", Ct));
        Assert.Null(await marketplace.GetPaymentAsync("acme", "pay-9999", Ct));
        Assert.Null(await marketplace.GetOrderAsync("initech", "ord-1001", Ct));
        Assert.Null(await marketplace.GetOrderAsync("acme", "ord-9999", Ct));
        Assert.Empty(await marketplace.GetOrderPaymentsAsync("initech", "ord-1001", Ct));
        Assert.Empty(await marketplace.GetOrderPaymentsAsync("acme", "ord-9999", Ct));
        Assert.Null(await marketplace.GetUserHistoryAsync("initech", "usr-1001", Ct));
        Assert.Null(await marketplace.GetUserHistoryAsync("acme", "usr-9999", Ct));
        Assert.Null(await marketplace.GetUserAsync("initech", "usr-1001", Ct));
        // Ids are case-sensitive.
        Assert.Null(await marketplace.GetPaymentAsync("acme", "PAY-1001", Ct));
        Assert.Null(await marketplace.GetOrderAsync("ACME", "ord-1001", Ct));

        Assert.Empty(ledger.Calls);
    }

    [Fact]
    public async Task Unknown_UserWithoutOrders_HasAnEmptyHistoryWithoutALedgerCall()
    {
        var (marketplace, ledger) = Create(data: MarketplaceSeed.Parse(SeedJson.MinimalValid));

        var history = await marketplace.GetUserHistoryAsync("t2", "u-x", Ct);

        Assert.NotNull(history);
        Assert.Empty(history.Orders);
        Assert.Empty(history.Disputes);
        Assert.Empty(ledger.Calls);
    }

    public static TheoryData<string?, string?> InvalidArguments() => new()
    {
        { null, "ord-1001" },
        { "", "ord-1001" },
        { "  ", "ord-1001" },
        { "acme", null },
        { "acme", "" },
        { "acme", " \t" },
    };

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    public async Task Unknown_InvalidArguments_ThrowBeforeAnyLedgerCall(string? tenantId, string? id)
    {
        var (marketplace, ledger) = Create();

        await Assert.ThrowsAnyAsync<ArgumentException>(() => marketplace.GetOrderAsync(tenantId!, id!, Ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => marketplace.GetPaymentAsync(tenantId!, id!, Ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => marketplace.GetOrderPaymentsAsync(tenantId!, id!, Ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => marketplace.GetUserHistoryAsync(tenantId!, id!, Ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => marketplace.GetUserAsync(tenantId!, id!, Ct));
        Assert.Empty(ledger.Calls);
    }

    [Fact]
    public async Task Unknown_AlreadyCancelledToken_ThrowsWithoutALedgerCall()
    {
        var (marketplace, ledger) = Create();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => marketplace.GetOrderAsync("acme", "ord-1001", cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => marketplace.GetPaymentAsync("acme", "pay-1001", cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => marketplace.GetOrderPaymentsAsync("acme", "ord-1001", cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => marketplace.GetUserHistoryAsync("acme", "usr-1001", cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => marketplace.GetUserAsync("acme", "usr-1001", cancellation.Token));
        Assert.Empty(ledger.Calls);
    }

    public static TheoryData<string> LedgerReads() => new() { "order", "payment", "orderPayments", "history" };

    private static Task Read(LedgerMarketplace marketplace, string read, CancellationToken cancellationToken) => read switch
    {
        "order" => marketplace.GetOrderAsync("acme", "ord-1001", cancellationToken),
        "payment" => marketplace.GetPaymentAsync("acme", "pay-1001", cancellationToken),
        "orderPayments" => marketplace.GetOrderPaymentsAsync("acme", "ord-1001", cancellationToken),
        "history" => marketplace.GetUserHistoryAsync("acme", "usr-1001", cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(read)),
    };

    [Theory]
    [MemberData(nameof(LedgerReads))]
    public async Task LedgerFails_Propagates(string read)
    {
        var failure = new InvalidOperationException("ledger down");
        var (marketplace, ledger) = Create(new FakeRefundLedger { ThrowOnCall = failure });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => Read(marketplace, read, Ct));

        Assert.Same(failure, exception);
        Assert.Single(ledger.Calls);
    }

    [Theory]
    [MemberData(nameof(LedgerReads))]
    public async Task LedgerFails_CancelledWhileReading_Propagates(string read)
    {
        var (marketplace, ledger) = Create(new FakeRefundLedger { WaitUntilCancelled = true });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = Read(marketplace, read, cancellation.Token);
        Assert.False(call.IsCompleted);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Single(ledger.Calls);
    }

    [Fact]
    public async Task LedgerFails_UserLookupNeedsNoLedger()
    {
        var (marketplace, ledger) = Create(new FakeRefundLedger { ThrowOnCall = new InvalidOperationException() });

        Assert.Equal("Ada Fernwood", (await marketplace.GetUserAsync("acme", "usr-1001", Ct))?.DisplayName);
        Assert.Empty(ledger.Calls);
    }

    [Theory]
    [InlineData(450.01)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task LedgerFails_AmountTheSeedCannotHold_Throws(decimal amount)
    {
        var (marketplace, _) = Create(new FakeRefundLedger().Set("acme", "pay-1001", amount));

        await Assert.ThrowsAsync<InvalidOperationException>(() => marketplace.GetPaymentAsync("acme", "pay-1001", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => marketplace.GetOrderAsync("acme", "ord-1001", Ct));
    }

    private static void AssertSingleCall(FakeRefundLedger ledger, string tenantId, params string[] paymentIds)
    {
        var call = Assert.Single(ledger.Calls);
        Assert.Equal(tenantId, call.TenantId);
        Assert.Equal(paymentIds, call.PaymentIds);
    }

    [Fact]
    public void Constructor_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new LedgerMarketplace(null!, new FakeRefundLedger()));
        Assert.Throws<ArgumentNullException>(() => new LedgerMarketplace(Seed, null!));
    }
}
