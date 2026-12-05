namespace SupportPilot.Marketplace.Tests;

public class InMemoryMarketplaceTests
{
    private readonly InMemoryMarketplace _reader = new(MarketplaceSeed.LoadEmbedded());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every reader method with an id of the acme seed that it finds.
    private static readonly (string Method, string Id)[] MethodsWithValidId =
    [
        (nameof(IMarketplaceReader.GetUserAsync), "usr-1001"),
        (nameof(IMarketplaceReader.GetOrderAsync), "ord-1001"),
        (nameof(IMarketplaceReader.GetPaymentAsync), "pay-1001"),
        (nameof(IMarketplaceReader.GetOrderPaymentsAsync), "ord-1001"),
        (nameof(IMarketplaceReader.GetUserHistoryAsync), "usr-1001"),
    ];

    public static TheoryData<string, string> Methods() => new(MethodsWithValidId);

    [Fact]
    public async Task GetOrderAsync_ReturnsSeededRecord()
    {
        var order = await _reader.GetOrderAsync("acme", "ord-1001", Ct);

        Assert.Equal(
            new Order("ord-1001", "acme", "usr-1001", "usr-2001", "Logo redesign", 450.00m, "USD", OrderStatus.Delivered,
                Utc(2026, 11, 2, 10, 0), Utc(2026, 11, 16, 17, 0), Utc(2026, 11, 14, 15, 20)),
            order);
    }

    [Fact]
    public async Task GetUserAsync_ReturnsSeededRecord()
    {
        var user = await _reader.GetUserAsync("acme", "usr-2001", Ct);

        Assert.Equal(
            new MarketplaceUser("usr-2001", "acme", "Mira Solenne", UserRole.Freelancer, "FR", Utc(2024, 11, 20, 10, 0)),
            user);
    }

    [Fact]
    public async Task GetPaymentAsync_ReturnsSeededRecord()
    {
        var payment = await _reader.GetPaymentAsync("globex", "pay-1001", Ct);

        Assert.Equal(
            new Payment("pay-1001", "globex", "ord-1001", 1200.00m, "GBP", PaymentStatus.Released,
                Utc(2026, 8, 3, 9, 5), null, null, Utc(2026, 8, 29, 10, 0), 0m),
            payment);
    }

    [Fact]
    public async Task Seed_HasClawbackOrderInAcmeOnly()
    {
        var order = await _reader.GetOrderAsync("acme", "ord-1008", Ct);
        var payment = await _reader.GetPaymentAsync("acme", "pay-1008", Ct);
        var history = await _reader.GetUserHistoryAsync("acme", "usr-1003", Ct);

        Assert.Equal(
            new Order("ord-1008", "acme", "usr-1003", "usr-2001", "Product photo retouching", 250.00m, "EUR", OrderStatus.Disputed,
                Utc(2026, 11, 3, 10, 0), Utc(2026, 11, 12, 17, 0), Utc(2026, 11, 10, 14, 0)),
            order);
        Assert.Equal(
            new Payment("pay-1008", "acme", "ord-1008", 250.00m, "EUR", PaymentStatus.Released,
                Utc(2026, 11, 3, 10, 5), null, null, Utc(2026, 11, 17, 14, 0), 0m),
            payment);
        Assert.Equal(["pay-1008"], (await _reader.GetOrderPaymentsAsync("acme", "ord-1008", Ct)).Select(p => p.Id));
        Assert.NotNull(history);
        Assert.Equal(["ord-1008"], history.Orders.Select(o => o.Id));
        Assert.Equal(
            new Dispute("dsp-1003", "acme", "ord-1008", "usr-1003", "The retouched photos do not match the agreed brief.",
                DisputeStatus.Open, Utc(2026, 11, 20, 9, 0), null, null),
            Assert.Single(history.Disputes));

        var acme = MarketplaceSeed.LoadEmbedded().Tenants["acme"];
        Assert.Equal((6, 6, 3), (acme.Orders.Count, acme.Payments.Count, acme.Disputes.Count));
        var globex = MarketplaceSeed.LoadEmbedded().Tenants["globex"];
        Assert.Equal((6, 6, 2), (globex.Orders.Count, globex.Payments.Count, globex.Disputes.Count));

        Assert.Null(await _reader.GetOrderAsync("globex", "ord-1008", Ct));
        Assert.Null(await _reader.GetPaymentAsync("globex", "pay-1008", Ct));
        Assert.Empty(await _reader.GetOrderPaymentsAsync("globex", "ord-1008", Ct));
        Assert.DoesNotContain("dsp-1003", globex.Disputes.Keys);
    }

    [Fact]
    public async Task GetUserAsync_IsScopedToTenant()
    {
        var acme = await _reader.GetUserAsync("acme", "usr-1001", Ct);
        var globex = await _reader.GetUserAsync("globex", "usr-1001", Ct);

        Assert.Equal(("acme", "Ada Fernwood"), (acme?.TenantId, acme?.DisplayName));
        Assert.Equal(("globex", "Rhea Calderbrook"), (globex?.TenantId, globex?.DisplayName));
        Assert.NotNull(await _reader.GetUserAsync("acme", "usr-1003", Ct));
        Assert.Null(await _reader.GetUserAsync("globex", "usr-1003", Ct));
    }

    [Fact]
    public async Task GetOrderAsync_IsScopedToTenant()
    {
        var acme = await _reader.GetOrderAsync("acme", "ord-1001", Ct);
        var globex = await _reader.GetOrderAsync("globex", "ord-1001", Ct);

        Assert.Equal(("acme", "Logo redesign"), (acme?.TenantId, acme?.Title));
        Assert.Equal(("globex", "Data pipeline audit"), (globex?.TenantId, globex?.Title));
        Assert.NotNull(await _reader.GetOrderAsync("globex", "ord-1006", Ct));
        Assert.Null(await _reader.GetOrderAsync("acme", "ord-1006", Ct));
    }

    [Fact]
    public async Task GetPaymentAsync_IsScopedToTenant()
    {
        var acme = await _reader.GetPaymentAsync("acme", "pay-1001", Ct);
        var globex = await _reader.GetPaymentAsync("globex", "pay-1001", Ct);

        Assert.Equal(("acme", PaymentStatus.OnHold, 450.00m), (acme?.TenantId, acme?.Status, acme?.Amount));
        Assert.Equal(("globex", PaymentStatus.Released, 1200.00m), (globex?.TenantId, globex?.Status, globex?.Amount));
        Assert.NotNull(await _reader.GetPaymentAsync("globex", "pay-1006", Ct));
        Assert.Null(await _reader.GetPaymentAsync("acme", "pay-1006", Ct));
    }

    [Fact]
    public async Task GetOrderPaymentsAsync_IsScopedToTenant()
    {
        var acme = await _reader.GetOrderPaymentsAsync("acme", "ord-1001", Ct);
        var globex = await _reader.GetOrderPaymentsAsync("globex", "ord-1001", Ct);

        var acmePayment = Assert.Single(acme);
        Assert.Equal(("acme", "pay-1001", 450.00m), (acmePayment.TenantId, acmePayment.Id, acmePayment.Amount));
        var globexPayment = Assert.Single(globex);
        Assert.Equal(("globex", "pay-1001", 1200.00m), (globexPayment.TenantId, globexPayment.Id, globexPayment.Amount));
        Assert.Single(await _reader.GetOrderPaymentsAsync("globex", "ord-1006", Ct));
        Assert.Empty(await _reader.GetOrderPaymentsAsync("acme", "ord-1006", Ct));
    }

    [Fact]
    public async Task GetUserHistoryAsync_IsScopedToTenant()
    {
        var acme = await _reader.GetUserHistoryAsync("acme", "usr-1001", Ct);
        var globex = await _reader.GetUserHistoryAsync("globex", "usr-1001", Ct);

        Assert.NotNull(acme);
        Assert.Equal("acme", acme.User.TenantId);
        Assert.Equal(["ord-1001", "ord-1002", "ord-1005"], acme.Orders.Select(order => order.Id));
        Assert.All(acme.Orders, order => Assert.Equal("acme", order.TenantId));
        Assert.Equal(["dsp-1002"], acme.Disputes.Select(dispute => dispute.Id));
        Assert.All(acme.Disputes, dispute => Assert.Equal("acme", dispute.TenantId));

        Assert.NotNull(globex);
        Assert.Equal("globex", globex.User.TenantId);
        Assert.Equal(["ord-1003", "ord-1005", "ord-1001"], globex.Orders.Select(order => order.Id));
        Assert.All(globex.Orders, order => Assert.Equal("globex", order.TenantId));
        Assert.Equal(["dsp-1002", "dsp-1001"], globex.Disputes.Select(dispute => dispute.Id));
        Assert.All(globex.Disputes, dispute => Assert.Equal("globex", dispute.TenantId));

        Assert.Null(await _reader.GetUserHistoryAsync("globex", "usr-1003", Ct));
    }

    [Fact]
    public async Task UnknownTenant_ReturnsNullOrEmpty()
    {
        Assert.Null(await _reader.GetUserAsync("initech", "usr-1001", Ct));
        Assert.Null(await _reader.GetOrderAsync("initech", "ord-1001", Ct));
        Assert.Null(await _reader.GetPaymentAsync("initech", "pay-1001", Ct));
        Assert.Empty(await _reader.GetOrderPaymentsAsync("initech", "ord-1001", Ct));
        Assert.Null(await _reader.GetUserHistoryAsync("initech", "usr-1001", Ct));
    }

    [Fact]
    public async Task UnknownId_ReturnsNullOrEmpty()
    {
        Assert.Null(await _reader.GetUserAsync("acme", "usr-9999", Ct));
        Assert.Null(await _reader.GetOrderAsync("acme", "ord-9999", Ct));
        Assert.Null(await _reader.GetPaymentAsync("acme", "pay-9999", Ct));
        Assert.Empty(await _reader.GetOrderPaymentsAsync("acme", "ord-9999", Ct));
        Assert.Null(await _reader.GetUserHistoryAsync("acme", "usr-9999", Ct));
    }

    [Fact]
    public async Task OnHoldPayment_HasReasonAndExpectedReleaseDate()
    {
        var payment = await _reader.GetPaymentAsync("acme", "pay-1001", Ct);

        Assert.NotNull(payment);
        Assert.Equal(PaymentStatus.OnHold, payment.Status);
        Assert.False(string.IsNullOrWhiteSpace(payment.HoldReason));
        Assert.Equal(Utc(2026, 11, 21, 15, 20), payment.ExpectedReleaseAt);
        Assert.Null(payment.ReleasedAt);

        var orderPayments = await _reader.GetOrderPaymentsAsync("acme", payment.OrderId, Ct);
        Assert.Contains(payment, orderPayments);
    }

    [Fact]
    public async Task GetUserHistory_Client_ReturnsOwnOrdersAndTheirDisputesNewestFirst()
    {
        var reader = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.History));

        var history = await reader.GetUserHistoryAsync("h", "c1", Ct);

        Assert.NotNull(history);
        Assert.Equal("c1", history.User.Id);
        Assert.Equal(["o2", "o4", "o1"], history.Orders.Select(order => order.Id));
        Assert.Equal(["d4", "d2", "d1"], history.Disputes.Select(dispute => dispute.Id));
    }

    [Fact]
    public async Task GetUserHistory_Freelancer_ReturnsOwnOrdersAndTheirDisputesNewestFirst()
    {
        var reader = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.History));

        var history = await reader.GetUserHistoryAsync("h", "f1", Ct);

        Assert.NotNull(history);
        Assert.Equal("f1", history.User.Id);
        Assert.Equal(["o4", "o3", "o1"], history.Orders.Select(order => order.Id));
        Assert.Equal(["d2", "d3", "d1"], history.Disputes.Select(dispute => dispute.Id));
    }

    [Fact]
    public async Task GetUserHistory_UserWithNoOrders_ReturnsEmptyLists()
    {
        var reader = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.History));

        var history = await reader.GetUserHistoryAsync("h", "c3", Ct);

        Assert.NotNull(history);
        Assert.Equal("c3", history.User.Id);
        Assert.Empty(history.Orders);
        Assert.Empty(history.Disputes);
    }

    [Fact]
    public async Task GetUserHistory_UnknownUser_ReturnsNull()
    {
        var reader = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.History));

        Assert.Null(await reader.GetUserHistoryAsync("h", "nobody", Ct));
    }

    public static TheoryData<string, string?, string?> InvalidArguments()
    {
        var data = new TheoryData<string, string?, string?>();
        foreach (var (method, validId) in MethodsWithValidId)
        {
            foreach (var invalid in new[] { null, "", "   " })
            {
                data.Add(method, invalid, validId);
                data.Add(method, "acme", invalid);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    public async Task InvalidArguments_Throw(string method, string? tenantId, string? id)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Call(_reader, method, tenantId!, id!, Ct));
    }

    [Fact]
    public async Task Lookups_AreCaseSensitive()
    {
        Assert.Null(await _reader.GetOrderAsync("acme", "ORD-1001", Ct));
        Assert.Null(await _reader.GetOrderAsync("ACME", "ord-1001", Ct));
        Assert.Null(await _reader.GetUserAsync("acme", "USR-1001", Ct));
        Assert.Null(await _reader.GetUserAsync("Acme", "usr-1001", Ct));
        Assert.Null(await _reader.GetPaymentAsync("acme", "PAY-1001", Ct));
        Assert.Null(await _reader.GetPaymentAsync("ACME", "pay-1001", Ct));
        Assert.Empty(await _reader.GetOrderPaymentsAsync("acme", "ORD-1001", Ct));
        Assert.Empty(await _reader.GetOrderPaymentsAsync("ACME", "ord-1001", Ct));
        Assert.Null(await _reader.GetUserHistoryAsync("acme", "USR-1001", Ct));
        Assert.Null(await _reader.GetUserHistoryAsync("ACME", "usr-1001", Ct));

        Assert.NotNull(await _reader.GetOrderAsync("acme", "ord-1001", Ct));
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task CancelledToken_Throws(string method, string id)
    {
        Assert.NotNull(await Call(_reader, method, "acme", id, Ct));
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(_reader, method, "acme", id, source.Token));
    }

    [Fact]
    public async Task ReturnedCollections_AreReadOnly()
    {
        var payments = await _reader.GetOrderPaymentsAsync("acme", "ord-1001", Ct);
        var history = await _reader.GetUserHistoryAsync("acme", "usr-1001", Ct);
        var noPayments = await _reader.GetOrderPaymentsAsync("initech", "ord-1001", Ct);
        Assert.NotNull(history);
        var extraPayment = payments[0] with { Id = "pay-extra" };

        AssertReadOnly(payments, extraPayment);
        AssertReadOnly(noPayments, extraPayment);
        AssertReadOnly(history.Orders, history.Orders[0] with { Id = "ord-extra" });
        AssertReadOnly(history.Disputes, history.Disputes[0] with { Id = "dsp-extra" });

        Assert.Equal(["pay-1001"], (await _reader.GetOrderPaymentsAsync("acme", "ord-1001", Ct)).Select(payment => payment.Id));
        Assert.Empty(await _reader.GetOrderPaymentsAsync("initech", "ord-1001", Ct));
        var again = await _reader.GetUserHistoryAsync("acme", "usr-1001", Ct);
        Assert.Equal(["ord-1001", "ord-1002", "ord-1005"], again!.Orders.Select(order => order.Id));
        Assert.Equal(["dsp-1002"], again.Disputes.Select(dispute => dispute.Id));
    }

    private static void AssertReadOnly<T>(IReadOnlyList<T> list, T extra)
    {
        Assert.False(list is T[], "A returned list must not be a mutable array.");
        var collection = Assert.IsAssignableFrom<ICollection<T>>(list);
        Assert.True(collection.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => collection.Add(extra));
        Assert.Throws<NotSupportedException>(() => collection.Clear());
    }

    private static async Task<object?> Call(IMarketplaceReader reader, string method, string tenantId, string id, CancellationToken cancellationToken) =>
        method switch
        {
            nameof(IMarketplaceReader.GetUserAsync) => await reader.GetUserAsync(tenantId, id, cancellationToken),
            nameof(IMarketplaceReader.GetOrderAsync) => await reader.GetOrderAsync(tenantId, id, cancellationToken),
            nameof(IMarketplaceReader.GetPaymentAsync) => await reader.GetPaymentAsync(tenantId, id, cancellationToken),
            nameof(IMarketplaceReader.GetOrderPaymentsAsync) => await reader.GetOrderPaymentsAsync(tenantId, id, cancellationToken),
            nameof(IMarketplaceReader.GetUserHistoryAsync) => await reader.GetUserHistoryAsync(tenantId, id, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unknown reader method."),
        };

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);
}
