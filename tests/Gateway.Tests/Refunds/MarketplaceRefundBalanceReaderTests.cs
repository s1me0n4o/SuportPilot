using SupportPilot.Gateway.Refunds;
using SupportPilot.Marketplace;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

public class MarketplaceRefundBalanceReaderTests
{
    private static readonly DateTimeOffset Created = DateTimeOffset.Parse("2026-12-01T08:00:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(450.00, 0, 450.00)]
    [InlineData(450.00, 300.00, 150.00)]
    [InlineData(450.00, 450.00, 0)]
    [InlineData(225.00, 300.00, 0)] // never below zero
    [InlineData(0, 0, 0)]
    public void RemainingAfter_SubtractsTheReservedAmount(decimal remaining, decimal reserved, decimal expected)
    {
        Assert.Equal(expected, new RefundBalance(0m, remaining).RemainingAfter(reserved));
    }

    [Fact]
    public async Task Read_NoRefunds_NothingRefundedAndAllRemaining()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());

        Assert.Equal(new RefundBalance(0m, 450.00m), await new MarketplaceRefundBalanceReader(marketplace).ReadAsync("acme", Request(), Ct));
    }

    [Fact]
    public async Task Read_PartialThenFullRefund_FollowsTheLiveState()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var reader = new MarketplaceRefundBalanceReader(marketplace);

        await marketplace.RefundPaymentsAsync(new PaymentRefund("acme", "key-1", "ord-1001", "usr-1001", ["pay-1001"], 225.00m, "USD"), Ct);
        Assert.Equal(new RefundBalance(225.00m, 225.00m), await reader.ReadAsync("acme", Request(), Ct));

        await marketplace.RefundPaymentsAsync(new PaymentRefund("acme", "key-2", "ord-1001", "usr-1001", ["pay-1001"], 225.00m, "USD"), Ct);
        Assert.Equal(new RefundBalance(450.00m, 0m), await reader.ReadAsync("acme", Request(), Ct));
    }

    [Fact]
    public async Task Read_SeedPaymentAlreadyRefunded_NothingRemains()
    {
        // acme pay-1005 is refunded in the seed.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var payment = (await marketplace.GetPaymentAsync("acme", "pay-1005", Ct))!;

        var balance = await new MarketplaceRefundBalanceReader(marketplace).ReadAsync(
            "acme", Request(payment.OrderId, [payment.Id], payment.Amount, payment.Currency), Ct);

        Assert.Equal(new RefundBalance(payment.Amount, 0m), balance);
    }

    [Fact]
    public async Task Read_RefundedCountsEveryPaymentOfTheOrder_RemainingOnlyTheListedOnes()
    {
        var reader = new MarketplaceRefundBalanceReader(new FakeMarketplaceReader(
            Payment("pay-a", 100.00m, 100.00m, PaymentStatus.Refunded),
            Payment("pay-b", 200.00m, 50.00m, PaymentStatus.OnHold),
            Payment("pay-c", 300.00m, 0m, PaymentStatus.OnHold)));

        Assert.Equal(new RefundBalance(150.00m, 150.00m), await reader.ReadAsync("acme", Request("ord-9", ["pay-b"], 200.00m), Ct));
        Assert.Equal(new RefundBalance(150.00m, 450.00m), await reader.ReadAsync("acme", Request("ord-9", ["pay-b", "pay-c", "pay-b"], 500.00m), Ct));
    }

    [Fact]
    public async Task Read_UnknownOrderPaymentOrCurrency_IsNull()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var reader = new MarketplaceRefundBalanceReader(marketplace);

        Assert.Null(await reader.ReadAsync("acme", Request(orderId: "ord-unknown"), Ct));
        Assert.Null(await reader.ReadAsync("unknown-tenant", Request(), Ct));
        Assert.Null(await reader.ReadAsync("acme", Request(paymentIds: ["pay-1001", "pay-unknown"]), Ct));
        Assert.Null(await reader.ReadAsync("acme", Request(paymentIds: []), Ct));
        Assert.Null(await reader.ReadAsync("acme", Request(currency: "EUR"), Ct));
    }

    [Fact]
    public async Task Read_BackendFails_Propagates()
    {
        var reader = new MarketplaceRefundBalanceReader(new FakeMarketplaceReader { ExceptionToThrow = new TimeoutException("backend") });

        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadAsync("acme", Request(), Ct));
    }

    private static RefundRequestView Request(
        string orderId = "ord-1001", string[]? paymentIds = null, decimal amount = 450.00m, string currency = "USD") =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), "usr-1001", orderId, paymentIds ?? ["pay-1001"], amount, currency,
            "reason", RefundRequestStatus.Pending, RefundRequestKind.Refund, Created, null, null, [], null, 0m, 0m);

    private static Payment Payment(string id, decimal amount, decimal refunded, PaymentStatus status) =>
        new(id, "acme", "ord-9", amount, "USD", status, Created,
            status == PaymentStatus.OnHold ? "Awaiting delivery" : null,
            status == PaymentStatus.OnHold ? Created.AddDays(7) : null,
            null, refunded);

    private sealed class FakeMarketplaceReader(params Payment[] payments) : IMarketplaceReader
    {
        public Exception? ExceptionToThrow { get; init; }

        public Task<IReadOnlyList<Payment>> GetOrderPaymentsAsync(string tenantId, string orderId, CancellationToken cancellationToken) =>
            ExceptionToThrow is null
                ? Task.FromResult<IReadOnlyList<Payment>>(payments.Where(payment => payment.OrderId == orderId).ToArray())
                : Task.FromException<IReadOnlyList<Payment>>(ExceptionToThrow);

        public Task<MarketplaceUser?> GetUserAsync(string tenantId, string userId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Order?> GetOrderAsync(string tenantId, string orderId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Payment?> GetPaymentAsync(string tenantId, string paymentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<UserHistory?> GetUserHistoryAsync(string tenantId, string userId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
