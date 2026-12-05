namespace SupportPilot.Marketplace.Tests;

public class InMemoryMarketplaceRefundTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] SeedTenants = ["acme", "globex"];

    // ord-1001 of acme: usr-1001 is the client, pay-1001 is OnHold, 450.00 USD.
    private static PaymentRefund Acme(
        string key = "key-1",
        string tenantId = "acme",
        string orderId = "ord-1001",
        string requesterId = "usr-1001",
        string[]? paymentIds = null,
        decimal amount = 450.00m,
        string currency = "USD",
        long? fencingToken = null) =>
        new(tenantId, key, orderId, requesterId, paymentIds ?? ["pay-1001"], amount, currency, fencingToken);

    // ord-1008 of acme: Disputed (dsp-1003 open), usr-1003 is the client, pay-1008 is Released, 250.00 EUR.
    private static PaymentRefund AcmeClawback(
        string key = "claw-1",
        string orderId = "ord-1008",
        string requesterId = "usr-1003",
        string[]? paymentIds = null,
        decimal amount = 250.00m,
        string currency = "EUR",
        long? fencingToken = null) =>
        new("acme", key, orderId, requesterId, paymentIds ?? ["pay-1008"], amount, currency, fencingToken, PaymentRefundKind.Clawback);

    [Fact]
    public async Task Refund_HeldFundsKind_ReleasedPayment_Refused()
    {
        // The same order, payment and amount as a valid clawback, but with the default (held-funds) kind.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var snapshot = await SnapshotAsync(marketplace);
        var order = await marketplace.GetOrderAsync("acme", "ord-1008", Ct);
        var heldFunds = AcmeClawback() with { Kind = default };
        Assert.Equal(PaymentRefundKind.HeldFunds, heldFunds.Kind);

        var result = await marketplace.RefundPaymentsAsync(heldFunds, Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.PaymentNotRefundable), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(order, await marketplace.GetOrderAsync("acme", "ord-1008", Ct));
    }

    [Fact]
    public async Task Refund_Clawback_DisputedOrderReleasedPayment_Refunds()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var before = await marketplace.GetPaymentAsync("acme", "pay-1008", Ct);
        var orderBefore = await marketplace.GetOrderAsync("acme", "ord-1008", Ct);

        var result = await marketplace.RefundPaymentsAsync(AcmeClawback(), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["pay-1008"], 250.00m, "EUR", Replayed: false), result, RefundedComparer);
        Assert.Equal(
            before! with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, ReleasedAt = null, RefundedAmount = 250.00m },
            await marketplace.GetPaymentAsync("acme", "pay-1008", Ct));
        Assert.Equal(orderBefore! with { Status = OrderStatus.Cancelled }, await marketplace.GetOrderAsync("acme", "ord-1008", Ct));
        // Nothing else moved: the held payments of acme are untouched.
        Assert.Equal(PaymentStatus.OnHold, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
        Assert.Equal(PaymentStatus.Released, (await marketplace.GetPaymentAsync("acme", "pay-1002", Ct))?.Status);
    }

    [Theory]
    [MemberData(nameof(IneligibleClawbacks))]
    public async Task Refund_Clawback_Ineligible_RefusedWithoutChange(PaymentRefund refund, PaymentRefundRefusal expected)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var snapshot = await SnapshotAsync(marketplace);
        var order = await marketplace.GetOrderAsync("acme", refund.OrderId, Ct);

        var result = await marketplace.RefundPaymentsAsync(refund, Ct);

        Assert.Equal(new PaymentRefundResult.Refused(expected), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(order, await marketplace.GetOrderAsync("acme", refund.OrderId, Ct));
    }

    public static TheoryData<PaymentRefund, PaymentRefundRefusal> IneligibleClawbacks() => new()
    {
        // ord-1003 is Disputed, but its pay-1003 is still OnHold: a clawback never takes held funds.
        { AcmeClawback(orderId: "ord-1003", requesterId: "usr-1002", paymentIds: ["pay-1003"], amount: 300.00m), PaymentRefundRefusal.PaymentNotRefundable },
        // ord-1004 is InProgress and its pay-1004 Pending: the order check comes first.
        { AcmeClawback(orderId: "ord-1004", requesterId: "usr-1002", paymentIds: ["pay-1004"], amount: 800.00m), PaymentRefundRefusal.OrderNotRefundable },
        // ord-1002 is Completed with a Released pay-1002: no open dispute, so no clawback.
        { AcmeClawback(orderId: "ord-1002", requesterId: "usr-1001", paymentIds: ["pay-1002"], amount: 200.00m, currency: "USD"), PaymentRefundRefusal.OrderNotRefundable },
        // usr-2001 is the freelancer of ord-1008; usr-1001 is another client.
        { AcmeClawback(requesterId: "usr-2001"), PaymentRefundRefusal.NotClient },
        { AcmeClawback(requesterId: "usr-1001"), PaymentRefundRefusal.NotClient },
        // More than the payment's 250.00 EUR; less is a partial clawback (Refund_AmountBelowRemaining_RefundsPartly).
        { AcmeClawback(amount: 250.01m), PaymentRefundRefusal.AmountMismatch },
        { AcmeClawback(currency: "USD"), PaymentRefundRefusal.CurrencyMismatch },
        // pay-1002 is Released, but of another order.
        { AcmeClawback(paymentIds: ["pay-1008", "pay-1002"], amount: 450.00m), PaymentRefundRefusal.PaymentNotRefundable },
    };

    // A clawback of the order o-xxx of tenant k (SeedJson.Clawbacks): its one Released payment p-o-xxx, 40 USD.
    private static PaymentRefund KClawback(string orderId, string tenantId = "k") =>
        new(tenantId, "claw-" + orderId, orderId, "c1", ["p-" + orderId], 40m, "USD", Kind: PaymentRefundKind.Clawback);

    [Theory]
    // No dispute record, though the order is Disputed.
    [InlineData("o-none")]
    // A dispute record on the order that is no longer Open.
    [InlineData("o-review")]
    [InlineData("o-resolved")]
    // The tenant's Open dispute is on another order (o-open).
    [InlineData("o-elsewhere")]
    // The Open dispute on the order was opened by the freelancer, not the client.
    [InlineData("o-freelancer")]
    public async Task Refund_Clawback_NoOpenDisputeRecord_RefusedWithoutChange(string orderId)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Clawbacks));
        var order = await marketplace.GetOrderAsync("k", orderId, Ct);
        var payment = await marketplace.GetPaymentAsync("k", "p-" + orderId, Ct);
        Assert.Equal(OrderStatus.Disputed, order?.Status);

        var result = await marketplace.RefundPaymentsAsync(KClawback(orderId), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable), result);
        Assert.Equal(order, await marketplace.GetOrderAsync("k", orderId, Ct));
        Assert.Equal(payment, await marketplace.GetPaymentAsync("k", "p-" + orderId, Ct));
        // Nothing was remembered under the key: the same call is refused again, not replayed.
        Assert.Equal(result, await marketplace.RefundPaymentsAsync(KClawback(orderId), Ct));
    }

    [Fact]
    public async Task Refund_Clawback_OpenDisputeRecord_Refunds()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Clawbacks));

        var result = await marketplace.RefundPaymentsAsync(KClawback("o-open"), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["p-o-open"], 40m, "USD", Replayed: false), result, RefundedComparer);
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("k", "p-o-open", Ct))?.Status);
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("k", "o-open", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_Clawback_DisputeResolvedInTheState_IsRefusedWithoutChange()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Clawbacks));
        var dispute = (await marketplace.GetUserHistoryAsync("k", "c1", Ct))!.Disputes.Single(d => d.Id == "d-open");
        marketplace.ReplaceDispute(dispute with
        {
            Status = DisputeStatus.Resolved,
            ResolvedAt = dispute.OpenedAt.AddDays(1),
            Resolution = "Kept as delivered.",
        });
        var order = await marketplace.GetOrderAsync("k", "o-open", Ct);
        var payment = await marketplace.GetPaymentAsync("k", "p-o-open", Ct);

        var result = await marketplace.RefundPaymentsAsync(KClawback("o-open"), Ct);

        // The check sees the resolved dispute in the state, not the Open one of the seed.
        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable), result);
        Assert.Equal(order, await marketplace.GetOrderAsync("k", "o-open", Ct));
        Assert.Equal(payment, await marketplace.GetPaymentAsync("k", "p-o-open", Ct));
        Assert.Equal(
            DisputeStatus.Resolved,
            (await marketplace.GetUserHistoryAsync("k", "c1", Ct))!.Disputes.Single(d => d.Id == "d-open").Status);
    }

    [Fact]
    public async Task Refund_Clawback_DisputeOpenedInTheState_Refunds()
    {
        // o-review's dispute is UnderReview in the seed; reopened in the state, the clawback goes through.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Clawbacks));
        Assert.IsType<PaymentRefundResult.Refused>(await marketplace.RefundPaymentsAsync(KClawback("o-review") with { IdempotencyKey = "first" }, Ct));
        var dispute = (await marketplace.GetUserHistoryAsync("k", "c1", Ct))!.Disputes.Single(d => d.Id == "d-review");
        marketplace.ReplaceDispute(dispute with { Status = DisputeStatus.Open });

        var result = await marketplace.RefundPaymentsAsync(KClawback("o-review"), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["p-o-review"], 40m, "USD", Replayed: false), result, RefundedComparer);
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("k", "o-review", Ct))?.Status);
    }

    [Fact]
    public void ReplaceDispute_UnknownDispute_Throws()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Clawbacks));
        var unknown = new Dispute("d-missing", "k", "o-open", "c1", "Reason", DisputeStatus.Open, DateTimeOffset.UnixEpoch, null, null);

        Assert.Throws<KeyNotFoundException>(() => marketplace.ReplaceDispute(unknown));
        Assert.Throws<KeyNotFoundException>(() => marketplace.ReplaceDispute(unknown with { Id = "d-open", TenantId = "nope" }));
        Assert.Throws<ArgumentNullException>(() => marketplace.ReplaceDispute(null!));
    }

    [Fact]
    public async Task Refund_Clawback_OpenDisputeOfAnotherTenant_DoesNotCount()
    {
        // k2 has an Open dispute on its own o-none; k's o-none still has none.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Clawbacks));

        Assert.Equal(
            new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable),
            await marketplace.RefundPaymentsAsync(KClawback("o-none"), Ct));
        Assert.Equal(PaymentStatus.Released, (await marketplace.GetPaymentAsync("k", "p-o-none", Ct))?.Status);
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(KClawback("o-none", "k2"), Ct));
    }

    [Fact]
    public async Task Refund_HeldFunds_DoesNotNeedADisputeRecord()
    {
        // A Delivered order with held funds and no dispute record is refunded as before.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));

        var result = await marketplace.RefundPaymentsAsync(
            new PaymentRefund("r", "k", "o-two", "c1", ["p-a", "p-b"], 30m, "USD"), Ct);

        Assert.IsType<PaymentRefundResult.Refunded>(result);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public async Task Refund_UndefinedKind_InvalidRequest(int kind)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var snapshot = await SnapshotAsync(marketplace);

        var clawback = await marketplace.RefundPaymentsAsync(AcmeClawback() with { Kind = (PaymentRefundKind)kind }, Ct);
        var heldFunds = await marketplace.RefundPaymentsAsync(Acme() with { Kind = (PaymentRefundKind)kind }, Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.InvalidRequest), clawback);
        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.InvalidRequest), heldFunds);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(OrderStatus.Disputed, (await marketplace.GetOrderAsync("acme", "ord-1008", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_SameKeyDifferentKind_Conflict()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(Acme(), Ct);
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(AcmeClawback(), Ct));
        var snapshot = await SnapshotAsync(marketplace);

        // Each key with the other kind and otherwise the same payload.
        var heldAsClawback = await marketplace.RefundPaymentsAsync(Acme() with { Kind = PaymentRefundKind.Clawback }, Ct);
        var clawbackAsHeld = await marketplace.RefundPaymentsAsync(AcmeClawback() with { Kind = PaymentRefundKind.HeldFunds }, Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.IdempotencyConflict), heldAsClawback);
        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.IdempotencyConflict), clawbackAsHeld);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
    }

    [Fact]
    public async Task Refund_Clawback_SameKey_Replays()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(AcmeClawback(), Ct);
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(AcmeClawback(), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["pay-1008"], 250.00m, "EUR", Replayed: true), result, RefundedComparer);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        // A new key now finds the order cancelled: no open dispute is left to claw back under.
        Assert.Equal(
            new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable),
            await marketplace.RefundPaymentsAsync(AcmeClawback(key: "claw-2"), Ct));
    }

    [Fact]
    public async Task Refund_Clawback_CancelledTokenThrowsWithoutChange()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var snapshot = await SnapshotAsync(marketplace);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => marketplace.RefundPaymentsAsync(AcmeClawback(), new CancellationToken(canceled: true)));

        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(OrderStatus.Disputed, (await marketplace.GetOrderAsync("acme", "ord-1008", Ct))?.Status);
        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(AcmeClawback(), Ct)).Replayed);
    }

    [Fact]
    public async Task Refund_Clawback_OlderFencingToken_IsFencedAndChangesNothing()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(fencingToken: 5), Ct));
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(AcmeClawback(fencingToken: 4), Ct);

        Assert.Equal(new PaymentRefundResult.Fenced(), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(OrderStatus.Disputed, (await marketplace.GetOrderAsync("acme", "ord-1008", Ct))?.Status);
        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(
            await marketplace.RefundPaymentsAsync(AcmeClawback(fencingToken: 5), Ct)).Replayed);
    }

    [Fact]
    public async Task Refund_EligiblePayment_MarksRefunded()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var before = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);
        var orderBefore = await marketplace.GetOrderAsync("acme", "ord-1001", Ct);

        var result = await marketplace.RefundPaymentsAsync(Acme(), Ct);

        var refunded = Assert.IsType<PaymentRefundResult.Refunded>(result);
        Assert.Equal(["pay-1001"], refunded.PaymentIds);
        Assert.Equal(450.00m, refunded.Amount);
        Assert.Equal("USD", refunded.Currency);
        Assert.False(refunded.Replayed);

        var after = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);
        Assert.Equal(
            before! with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, ReleasedAt = null, RefundedAmount = 450.00m },
            after);
        Assert.Equal(PaymentStatus.Refunded, Assert.Single(await marketplace.GetOrderPaymentsAsync("acme", "ord-1001", Ct)).Status);

        // pay-1001 is the order's only payment, so the full refund cancels the order; the other tenant's pay-1001 is untouched.
        Assert.Equal(orderBefore! with { Status = OrderStatus.Cancelled }, await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        Assert.Equal(PaymentStatus.Released, (await marketplace.GetPaymentAsync("globex", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_SeveralPayments_RefundsAllWithSummedAmount()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));

        var result = await marketplace.RefundPaymentsAsync(
            new PaymentRefund("r", "k", "o-two", "c1", ["p-b", "p-a"], 30m, "USD"), Ct);

        var refunded = Assert.IsType<PaymentRefundResult.Refunded>(result);
        Assert.Equal(["p-b", "p-a"], refunded.PaymentIds);
        Assert.All(await marketplace.GetOrderPaymentsAsync("r", "o-two", Ct), payment =>
        {
            Assert.Equal(PaymentStatus.Refunded, payment.Status);
            Assert.Null(payment.HoldReason);
            Assert.Null(payment.ExpectedReleaseAt);
        });

        // Tenant s has the same order and payment ids; its payments are not touched.
        Assert.All(await marketplace.GetOrderPaymentsAsync("s", "o-two", Ct), payment => Assert.Equal(PaymentStatus.Pending, payment.Status));
    }

    [Fact]
    public async Task Refund_SameKey_Replays()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(Acme(), Ct);
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(Acme(), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", Replayed: true), result, RefundedComparer);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
    }

    [Theory]
    [MemberData(nameof(DifferentPayloads))]
    public async Task Refund_SameKeyDifferentPayload_Conflict(PaymentRefund different)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(Acme(), Ct);
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(different, Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.IdempotencyConflict), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
    }

    public static TheoryData<PaymentRefund> DifferentPayloads() => new()
    {
        Acme(orderId: "ord-1004"),
        Acme(requesterId: "usr-1002"),
        Acme(paymentIds: ["pay-1004"]),
        Acme(amount: 450.01m),
        Acme(currency: "EUR"),
    };

    [Fact]
    public async Task Refund_SameKeyInAnotherTenant_IsIndependent()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(Acme(), Ct);

        // globex ord-1002: usr-1002 is the client, pay-1002 is OnHold, 950 USD.
        var result = await marketplace.RefundPaymentsAsync(
            new PaymentRefund("globex", "key-1", "ord-1002", "usr-1002", ["pay-1002"], 950m, "USD"), Ct);

        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(result).Replayed);
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("globex", "pay-1002", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_RefusedThenEligible_RetryWithSameKeyChecksAgain()
    {
        // Refusals are not remembered: the same key with a corrected payload is not a conflict.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());

        var refused = await marketplace.RefundPaymentsAsync(Acme(amount: 450.01m), Ct);
        var retried = await marketplace.RefundPaymentsAsync(Acme(), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.AmountMismatch), refused);
        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(retried).Replayed);
    }

    [Fact]
    public async Task Refund_AlreadyRefunded_Refused()
    {
        // A partial refund of o-two keeps the order refundable, so the payment check is what refuses p-a again.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));
        await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "first", "o-two", "c1", ["p-a"], 10m, "USD"), Ct);
        var snapshot = await SnapshotAsync(marketplace, "r", "s");

        var second = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "second", "o-two", "c1", ["p-a"], 10m, "USD"), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.PaymentNotRefundable), second);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace, "r", "s"));
    }

    [Fact]
    public async Task Refund_AlreadyFullyRefunded_OrderNotRefundable()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(Acme(key: "first"), Ct);
        var snapshot = await SnapshotAsync(marketplace);

        var second = await marketplace.RefundPaymentsAsync(Acme(key: "second"), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable), second);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
    }

    [Fact]
    public async Task Refund_SeededRefundedPayment_Refused()
    {
        // acme ord-1005 is Cancelled and its pay-1005 already Refunded; the order check comes first.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());

        var result = await marketplace.RefundPaymentsAsync(Acme(orderId: "ord-1005", paymentIds: ["pay-1005"], amount: 150m), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable), result);
    }

    [Fact]
    public async Task Refund_ReleasedPayment_Refused()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));
        var snapshot = await SnapshotAsync(marketplace, "r", "s");

        var result = await marketplace.RefundPaymentsAsync(
            new PaymentRefund("r", "k", "o-released", "c1", ["p-released"], 40m, "USD"), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.PaymentNotRefundable), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace, "r", "s"));
    }

    [Theory]
    [InlineData("o-completed", "p-completed", 5)]
    [InlineData("o-cancelled", "p-cancelled", 6)]
    public async Task Refund_OrderNotRefundable_Refused(string orderId, string paymentId, decimal amount)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));
        var snapshot = await SnapshotAsync(marketplace, "r", "s");

        var result = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k", orderId, "c1", [paymentId], amount, "USD"), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace, "r", "s"));
    }

    [Fact]
    public async Task Refund_PaymentCurrencyDiffersFromOrder_CurrencyMismatch()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));

        // The order is in EUR and its payment in USD: neither currency matches both.
        var asUsd = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k1", "o-mixed", "c1", ["p-mixed-usd"], 50m, "USD"), Ct);
        var asEur = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k2", "o-mixed", "c1", ["p-mixed-usd"], 50m, "EUR"), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.CurrencyMismatch), asUsd);
        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.CurrencyMismatch), asEur);
        Assert.Equal(PaymentStatus.Pending, (await marketplace.GetPaymentAsync("r", "p-mixed-usd", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_OnePaymentIneligible_RefusesWholeRequest()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));
        var snapshot = await SnapshotAsync(marketplace, "r", "s");

        var result = await marketplace.RefundPaymentsAsync(
            new PaymentRefund("r", "k", "o-two", "c1", ["p-a", "p-released"], 50m, "USD"), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.PaymentNotRefundable), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace, "r", "s"));
    }

    [Theory]
    [MemberData(nameof(IneligibleRefunds))]
    public async Task Refund_Ineligible_RefusedWithoutChange(PaymentRefund refund, PaymentRefundRefusal expected)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(refund, Ct);

        Assert.Equal(new PaymentRefundResult.Refused(expected), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
    }

    public static TheoryData<PaymentRefund, PaymentRefundRefusal> IneligibleRefunds() => new()
    {
        // More than the payment's 450.00 USD; less is a partial refund (Refund_AmountBelowRemaining_RefundsPartly), and
        // three decimals are an invalid request (Refund_AmountAboveRemainingOrMalformed_Refused).
        { Acme(amount: 450.01m), PaymentRefundRefusal.AmountMismatch },
        { Acme(currency: "EUR"), PaymentRefundRefusal.CurrencyMismatch },
        // pay-1003 belongs to ord-1003.
        { Acme(paymentIds: ["pay-1003"], amount: 300m), PaymentRefundRefusal.PaymentNotRefundable },
        { Acme(paymentIds: ["pay-9999"]), PaymentRefundRefusal.PaymentNotRefundable },
        // usr-2001 is the freelancer of ord-1001; usr-1002 is another client.
        { Acme(requesterId: "usr-2001"), PaymentRefundRefusal.NotClient },
        { Acme(requesterId: "usr-1002"), PaymentRefundRefusal.NotClient },
        { Acme(orderId: "ord-9999"), PaymentRefundRefusal.OrderNotFound },
        // ord-1006 exists only in globex.
        { Acme(orderId: "ord-1006", paymentIds: ["pay-1006"], amount: 220m), PaymentRefundRefusal.OrderNotFound },
        { Acme(tenantId: "initech"), PaymentRefundRefusal.OrderNotFound },
        { Acme(tenantId: "ACME"), PaymentRefundRefusal.OrderNotFound },
    };

    [Theory]
    [MemberData(nameof(BelowRemaining))]
    public async Task Refund_AmountBelowRemaining_RefundsPartly(PaymentRefund refund, string paymentId)
    {
        // These cases expected AmountMismatch before partial refunds; now they refund part of the payment.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var before = await marketplace.GetPaymentAsync("acme", paymentId, Ct);
        var order = await marketplace.GetOrderAsync("acme", refund.OrderId, Ct);

        var result = await marketplace.RefundPaymentsAsync(refund, Ct);

        Assert.Equal(new PaymentRefundResult.Refunded([paymentId], refund.Amount, refund.Currency, Replayed: false), result, RefundedComparer);
        Assert.Equal(before! with { RefundedAmount = refund.Amount }, await marketplace.GetPaymentAsync("acme", paymentId, Ct));
        Assert.Equal(order, await marketplace.GetOrderAsync("acme", refund.OrderId, Ct));
    }

    public static TheoryData<PaymentRefund, string> BelowRemaining() => new()
    {
        { Acme(amount: 400.00m), "pay-1001" },
        { AcmeClawback(amount: 200.00m), "pay-1008" },
    };

    [Fact]
    public async Task Refund_PartialAmount_KeepsPaymentStatusAndTracksRefundedAmount()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var before = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);
        var orderBefore = await marketplace.GetOrderAsync("acme", "ord-1001", Ct);

        var result = await marketplace.RefundPaymentsAsync(Acme(amount: 225.00m), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["pay-1001"], 225.00m, "USD", Replayed: false), result, RefundedComparer);
        var after = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);
        // Still OnHold with its hold fields; only the refunded amount moved.
        Assert.Equal(before! with { RefundedAmount = 225.00m }, after);
        Assert.Equal(PaymentStatus.OnHold, after!.Status);
        Assert.NotNull(after.HoldReason);
        Assert.NotNull(after.ExpectedReleaseAt);
        Assert.Equal(225.00m, after.RefundedAmount);
        Assert.Equal(225.00m, after.RemainingAmount);
        Assert.Equal(orderBefore, await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        Assert.Equal(OrderStatus.Delivered, orderBefore!.Status);
        // The other tenant's pay-1001 is untouched.
        Assert.Equal(0m, (await marketplace.GetPaymentAsync("globex", "pay-1001", Ct))?.RefundedAmount);
    }

    [Fact]
    public async Task Refund_PartialThenRest_RefundsFullyAndCancelsOrder()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var before = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);
        var orderBefore = await marketplace.GetOrderAsync("acme", "ord-1001", Ct);
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(key: "first", amount: 225.00m), Ct));

        var rest = await marketplace.RefundPaymentsAsync(Acme(key: "second", amount: 225.00m), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["pay-1001"], 225.00m, "USD", Replayed: false), rest, RefundedComparer);
        Assert.Equal(
            before! with
            {
                Status = PaymentStatus.Refunded,
                HoldReason = null,
                ExpectedReleaseAt = null,
                ReleasedAt = null,
                RefundedAmount = 450.00m,
            },
            await marketplace.GetPaymentAsync("acme", "pay-1001", Ct));
        Assert.Equal(orderBefore! with { Status = OrderStatus.Cancelled }, await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        var snapshot = await SnapshotAsync(marketplace);

        // Nothing is left: a third refund of 0.01 is refused (the cancelled order is checked before its payments).
        var third = await marketplace.RefundPaymentsAsync(Acme(key: "third", amount: 0.01m), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable), third);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
    }

    [Fact]
    public async Task Refund_FullyRefundedPaymentOfOpenOrder_PaymentNotRefundable()
    {
        // o-two stays Delivered while p-b is unrefunded, so the payment check is what refuses the fully refunded p-a.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k1", "o-two", "c1", ["p-a"], 4m, "USD"), Ct));
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k2", "o-two", "c1", ["p-a"], 6m, "USD"), Ct));
        var snapshot = await SnapshotAsync(marketplace, "r", "s");

        var third = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k3", "o-two", "c1", ["p-a"], 0.01m, "USD"), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.PaymentNotRefundable), third);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace, "r", "s"));
        var pa = await marketplace.GetPaymentAsync("r", "p-a", Ct);
        Assert.Equal((PaymentStatus.Refunded, 10m), (pa!.Status, pa.RefundedAmount));
        Assert.Equal(OrderStatus.Delivered, (await marketplace.GetOrderAsync("r", "o-two", Ct))?.Status);
    }

    [Theory]
    [MemberData(nameof(AboveRemainingOrMalformed))]
    public async Task Refund_AmountAboveRemainingOrMalformed_Refused(decimal earlier, decimal amount, PaymentRefundRefusal expected)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        if (earlier > 0)
        {
            Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(key: "earlier", amount: earlier), Ct));
        }

        var snapshot = await SnapshotAsync(marketplace);
        var order = await marketplace.GetOrderAsync("acme", "ord-1001", Ct);

        var result = await marketplace.RefundPaymentsAsync(Acme(amount: amount), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(expected), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(order, await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        Assert.Equal(earlier, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.RefundedAmount);
    }

    public static TheoryData<decimal, decimal, PaymentRefundRefusal> AboveRemainingOrMalformed() => new()
    {
        { 225.00m, 225.01m, PaymentRefundRefusal.AmountMismatch },
        { 225.00m, 450.00m, PaymentRefundRefusal.AmountMismatch },
        { 0m, 450.01m, PaymentRefundRefusal.AmountMismatch },
        { 0m, 450.001m, PaymentRefundRefusal.InvalidRequest },
        { 0m, 0.001m, PaymentRefundRefusal.InvalidRequest },
        { 225.00m, 100.005m, PaymentRefundRefusal.InvalidRequest },
    };

    [Fact]
    public async Task Refund_MultiplePayments_FillsInListedOrder()
    {
        // o-three: p-1 OnHold 10, p-2 OnHold 20, p-3 Pending 30 USD.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.ThreePayments));
        var p1 = await marketplace.GetPaymentAsync("p", "p-1", Ct);
        var p2 = await marketplace.GetPaymentAsync("p", "p-2", Ct);
        var p3 = await marketplace.GetPaymentAsync("p", "p-3", Ct);

        var result = await marketplace.RefundPaymentsAsync(new PaymentRefund("p", "k1", "o-three", "c1", ["p-1", "p-2", "p-3"], 15m, "USD"), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["p-1", "p-2", "p-3"], 15m, "USD", Replayed: false), result, RefundedComparer);
        // The first is refunded in full, the second partly, and the third takes nothing.
        Assert.Equal(
            p1! with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, RefundedAmount = 10m },
            await marketplace.GetPaymentAsync("p", "p-1", Ct));
        Assert.Equal(p2! with { RefundedAmount = 5m }, await marketplace.GetPaymentAsync("p", "p-2", Ct));
        Assert.Equal(p3, await marketplace.GetPaymentAsync("p", "p-3", Ct));
        Assert.Equal(OrderStatus.Delivered, (await marketplace.GetOrderAsync("p", "o-three", Ct))?.Status);

        // The rest (15 of p-2 and 30 of p-3) refunds every payment in full and cancels the order.
        Assert.IsType<PaymentRefundResult.Refunded>(
            await marketplace.RefundPaymentsAsync(new PaymentRefund("p", "k2", "o-three", "c1", ["p-2", "p-3"], 45m, "USD"), Ct));
        Assert.All(await marketplace.GetOrderPaymentsAsync("p", "o-three", Ct), payment =>
        {
            Assert.Equal(PaymentStatus.Refunded, payment.Status);
            Assert.Equal(payment.Amount, payment.RefundedAmount);
        });
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("p", "o-three", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_MultiplePayments_ListedOrderNotCreationOrder()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.ThreePayments));
        var p1 = await marketplace.GetPaymentAsync("p", "p-1", Ct);
        var p2 = await marketplace.GetPaymentAsync("p", "p-2", Ct);

        Assert.IsType<PaymentRefundResult.Refunded>(
            await marketplace.RefundPaymentsAsync(new PaymentRefund("p", "k1", "o-three", "c1", ["p-3", "p-2", "p-1"], 35m, "USD"), Ct));

        var p3 = await marketplace.GetPaymentAsync("p", "p-3", Ct);
        Assert.Equal((PaymentStatus.Refunded, 30m), (p3!.Status, p3.RefundedAmount));
        Assert.Equal(p2! with { RefundedAmount = 5m }, await marketplace.GetPaymentAsync("p", "p-2", Ct));
        Assert.Equal(p1, await marketplace.GetPaymentAsync("p", "p-1", Ct));
    }

    [Fact]
    public async Task Refund_MultiplePayments_MoreThanRemainingSum_AmountMismatch()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.ThreePayments));
        Assert.IsType<PaymentRefundResult.Refunded>(
            await marketplace.RefundPaymentsAsync(new PaymentRefund("p", "k1", "o-three", "c1", ["p-2"], 5m, "USD"), Ct));
        var payments = await marketplace.GetOrderPaymentsAsync("p", "o-three", Ct);

        // p-1 and p-2 have 10 + 15 left.
        var result = await marketplace.RefundPaymentsAsync(new PaymentRefund("p", "k2", "o-three", "c1", ["p-1", "p-2"], 25.01m, "USD"), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.AmountMismatch), result);
        Assert.Equal(payments, await marketplace.GetOrderPaymentsAsync("p", "o-three", Ct));
        Assert.IsType<PaymentRefundResult.Refunded>(
            await marketplace.RefundPaymentsAsync(new PaymentRefund("p", "k2", "o-three", "c1", ["p-1", "p-2"], 25m, "USD"), Ct));
    }

    [Fact]
    public async Task Refund_PartialClawback_TracksRefundedAmount()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var before = await marketplace.GetPaymentAsync("acme", "pay-1008", Ct);
        var orderBefore = await marketplace.GetOrderAsync("acme", "ord-1008", Ct);

        var partial = await marketplace.RefundPaymentsAsync(AcmeClawback(amount: 100.00m), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["pay-1008"], 100.00m, "EUR", Replayed: false), partial, RefundedComparer);
        var after = await marketplace.GetPaymentAsync("acme", "pay-1008", Ct);
        Assert.Equal(before! with { RefundedAmount = 100.00m }, after);
        Assert.Equal(PaymentStatus.Released, after!.Status);
        Assert.NotNull(after.ReleasedAt);
        Assert.Equal(orderBefore, await marketplace.GetOrderAsync("acme", "ord-1008", Ct));
        Assert.Equal(OrderStatus.Disputed, orderBefore!.Status);

        var rest = await marketplace.RefundPaymentsAsync(AcmeClawback(key: "claw-2", amount: 150.00m), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["pay-1008"], 150.00m, "EUR", Replayed: false), rest, RefundedComparer);
        Assert.Equal(
            before with { Status = PaymentStatus.Refunded, ReleasedAt = null, RefundedAmount = 250.00m },
            await marketplace.GetPaymentAsync("acme", "pay-1008", Ct));
        Assert.Equal(orderBefore with { Status = OrderStatus.Cancelled }, await marketplace.GetOrderAsync("acme", "ord-1008", Ct));
    }

    [Fact]
    public async Task Refund_PartialAmount_SameKeyReplays()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(Acme(amount: 225.00m), Ct);
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(Acme(amount: 225.00m), Ct);

        Assert.Equal(new PaymentRefundResult.Refunded(["pay-1001"], 225.00m, "USD", Replayed: true), result, RefundedComparer);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(225.00m, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.RefundedAmount);
    }

    [Theory]
    [InlineData("225.01")]
    [InlineData("450.00")]
    [InlineData("100.00")]
    public async Task Refund_PartialAmount_SameKeyOtherAmount_Conflict(string other)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(Acme(amount: 225.00m), Ct);
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(Acme(amount: decimal.Parse(other, System.Globalization.CultureInfo.InvariantCulture)), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.IdempotencyConflict), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
    }

    [Fact]
    public async Task Refund_PartialAmount_CancelledTokenThrowsWithoutChange()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var snapshot = await SnapshotAsync(marketplace);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => marketplace.RefundPaymentsAsync(Acme(amount: 225.00m), new CancellationToken(canceled: true)));

        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(0m, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.RefundedAmount);
    }

    [Fact]
    public async Task Refund_PartialAmount_OlderFencingToken_IsFencedAndChangesNothing()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(key: "first", amount: 100.00m, fencingToken: 5), Ct));
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(Acme(key: "second", amount: 100.00m, fencingToken: 4), Ct);

        Assert.Equal(new PaymentRefundResult.Fenced(), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(100.00m, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.RefundedAmount);
    }

    [Fact]
    public async Task Refund_ConcurrentPartialRefunds_NeverRefundMoreThanTheAmount()
    {
        // 40 refunds of 100.00 with different keys race for pay-1001's 450.00: exactly four fit.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        using var start = new ManualResetEventSlim();

        var calls = Enumerable.Range(0, 40)
            .Select(index => Task.Run(() =>
            {
                start.Wait(Ct);
                return marketplace.RefundPaymentsAsync(Acme(key: $"key-{index}", amount: 100.00m), Ct);
            }, Ct))
            .ToArray();
        start.Set();
        var results = await Task.WhenAll(calls);

        Assert.Equal(4, results.Count(result => result is PaymentRefundResult.Refunded));
        Assert.Equal(36, results.Count(result => result == new PaymentRefundResult.Refused(PaymentRefundRefusal.AmountMismatch)));
        var payment = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);
        Assert.Equal((PaymentStatus.OnHold, 400.00m, 50.00m), (payment!.Status, payment.RefundedAmount, payment.RemainingAmount));
        Assert.Equal(OrderStatus.Delivered, (await marketplace.GetOrderAsync("acme", "ord-1001", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_ConcurrentPartialRefunds_ThatFit_AllSucceed()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        using var start = new ManualResetEventSlim();

        var calls = Enumerable.Range(0, 2)
            .Select(index => Task.Run(() =>
            {
                start.Wait(Ct);
                return marketplace.RefundPaymentsAsync(Acme(key: $"key-{index}", amount: 225.00m), Ct);
            }, Ct))
            .ToArray();
        start.Set();
        var results = await Task.WhenAll(calls);

        Assert.All(results, result => Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(result).Replayed));
        var payment = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);
        Assert.Equal((PaymentStatus.Refunded, 450.00m), (payment!.Status, payment.RefundedAmount));
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("acme", "ord-1001", Ct))?.Status);
    }

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task Refund_InvalidInput_RefusedAsInvalidRequest(PaymentRefund refund)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(refund, Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.InvalidRequest), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
    }

    public static TheoryData<PaymentRefund> InvalidRequests() => new()
    {
        Acme(paymentIds: []),
        Acme(paymentIds: ["pay-1001", "pay-1001"]),
        Acme(paymentIds: ["pay-1001", " "]),
        Acme(paymentIds: [""]),
        Acme(amount: 0m),
        Acme(amount: -450m),
        Acme(currency: "usd"),
        Acme(currency: "US"),
        Acme(currency: "USDX"),
        Acme(currency: "USD\n"),
        Acme(currency: ""),
        Acme() with { PaymentIds = null! },
        Acme() with { Currency = null! },
    };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Refund_InvalidInput_BlankIdentifierThrows(string? blank)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());

        foreach (var refund in new[]
        {
            Acme() with { TenantId = blank! },
            Acme() with { IdempotencyKey = blank! },
            Acme() with { OrderId = blank! },
            Acme() with { RequesterId = blank! },
        })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => marketplace.RefundPaymentsAsync(refund, Ct));
        }

        Assert.Equal(PaymentStatus.OnHold, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_InvalidInput_NullRefundThrows()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());

        await Assert.ThrowsAsync<ArgumentNullException>(() => marketplace.RefundPaymentsAsync(null!, Ct));
    }

    [Fact]
    public async Task Refund_InvalidInput_CancelledTokenThrowsWithoutChange()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var snapshot = await SnapshotAsync(marketplace);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => marketplace.RefundPaymentsAsync(Acme(), new CancellationToken(canceled: true)));

        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        // Nothing was remembered either: the key still refunds for real.
        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(), Ct)).Replayed);
    }

    [Fact]
    public async Task Refund_ConcurrentDifferentKeys_ExactlyOneSucceeds()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        using var start = new ManualResetEventSlim();

        var calls = Enumerable.Range(0, 50)
            .Select(index => Task.Run(() =>
            {
                start.Wait(Ct);
                return marketplace.RefundPaymentsAsync(Acme(key: $"key-{index}"), Ct);
            }, Ct))
            .ToArray();
        start.Set();
        var results = await Task.WhenAll(calls);

        Assert.Single(results, result => result is PaymentRefundResult.Refunded);
        // The winner refunds the order's only payment, which cancels the order: every later key finds it not refundable.
        Assert.Equal(49, results.Count(result => result == new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable)));
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_ConcurrentSameKey_OneRefundOthersReplay()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());

        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => marketplace.RefundPaymentsAsync(Acme(), Ct), Ct)));

        var refunded = results.Select(result => Assert.IsType<PaymentRefundResult.Refunded>(result)).ToArray();
        Assert.Single(refunded, result => !result.Replayed);
    }

    [Fact]
    public async Task Refund_FullRefund_CancelsOrderInReadsAndHistory()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var before = await marketplace.GetOrderAsync("acme", "ord-1001", Ct);

        await marketplace.RefundPaymentsAsync(Acme(), Ct);

        Assert.Equal(before! with { Status = OrderStatus.Cancelled }, await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        var history = await marketplace.GetUserHistoryAsync("acme", "usr-1001", Ct);
        Assert.Equal(OrderStatus.Cancelled, Assert.Single(history!.Orders, order => order.Id == "ord-1001").Status);
        // The other tenant's ord-1001 is untouched.
        Assert.NotEqual(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("globex", "ord-1001", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_PartialThenRest_CancelsOrderOnlyWhenEveryPaymentIsRefunded()
    {
        // o-two (Delivered): p-a 10 USD and p-b 20 USD.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));

        var first = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k1", "o-two", "c1", ["p-a"], 10m, "USD"), Ct);

        Assert.IsType<PaymentRefundResult.Refunded>(first);
        Assert.Equal(OrderStatus.Delivered, (await marketplace.GetOrderAsync("r", "o-two", Ct))?.Status);

        var second = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k2", "o-two", "c1", ["p-b"], 20m, "USD"), Ct);

        Assert.IsType<PaymentRefundResult.Refunded>(second);
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("r", "o-two", Ct))?.Status);
        var history = await marketplace.GetUserHistoryAsync("r", "c1", Ct);
        Assert.Equal(OrderStatus.Cancelled, Assert.Single(history!.Orders, order => order.Id == "o-two").Status);
        Assert.Equal(2, (await marketplace.GetOrderPaymentsAsync("r", "o-two", Ct)).Count);
        // Tenant s has the same order id; its order is untouched.
        Assert.Equal(OrderStatus.Delivered, (await marketplace.GetOrderAsync("s", "o-two", Ct))?.Status);
    }

    [Fact]
    public async Task Refund_ReplayAndRefusal_LeaveOrderUnchanged()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var untouched = await marketplace.GetOrderAsync("acme", "ord-1001", Ct);

        // A refusal changes neither the payments nor the order.
        Assert.IsType<PaymentRefundResult.Refused>(await marketplace.RefundPaymentsAsync(Acme(amount: 450.01m), Ct));
        Assert.Equal(untouched, await marketplace.GetOrderAsync("acme", "ord-1001", Ct));

        await marketplace.RefundPaymentsAsync(Acme(), Ct);
        var cancelled = await marketplace.GetOrderAsync("acme", "ord-1001", Ct);
        var snapshot = await SnapshotAsync(marketplace);

        // A replay changes nothing.
        Assert.True(Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(), Ct)).Replayed);
        Assert.Equal(cancelled, await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
    }

    [Fact]
    public async Task Refund_AfterFullRefund_OrderNotRefundable()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));
        await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k1", "o-two", "c1", ["p-a", "p-b"], 30m, "USD"), Ct);

        // The cancelled order refuses any new refund before its payments are looked at.
        var again = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k2", "o-two", "c1", ["p-a"], 10m, "USD"), Ct);

        Assert.Equal(new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable), again);
    }

    [Fact]
    public async Task Refund_ConcurrentSameKey_ChangesPaymentsAndOrderOnce()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var before = await marketplace.GetOrderAsync("acme", "ord-1001", Ct);
        using var start = new ManualResetEventSlim();

        var calls = Enumerable.Range(0, 2)
            .Select(_ => Task.Run(() =>
            {
                start.Wait(Ct);
                return marketplace.RefundPaymentsAsync(Acme(), Ct);
            }, Ct))
            .ToArray();
        start.Set();
        var results = (await Task.WhenAll(calls)).Select(result => Assert.IsType<PaymentRefundResult.Refunded>(result)).ToArray();

        Assert.Equal([false, true], results.Select(result => result.Replayed).Order());
        Assert.Equal(before! with { Status = OrderStatus.Cancelled }, await marketplace.GetOrderAsync("acme", "ord-1001", Ct));
        Assert.Equal(PaymentStatus.Refunded, Assert.Single(await marketplace.GetOrderPaymentsAsync("acme", "ord-1001", Ct)).Status);
    }

    [Fact]
    public async Task RefundPaymentsAsync_OlderFencingToken_IsFencedAndChangesNothing()
    {
        // o-two (Delivered): p-a 10 USD and p-b 20 USD.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(
            new PaymentRefund("r", "k1", "o-two", "c1", ["p-a"], 10m, "USD", FencingToken: 5), Ct));
        var snapshot = await SnapshotAsync(marketplace, "r", "s");
        var order = await marketplace.GetOrderAsync("r", "o-two", Ct);

        var result = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k2", "o-two", "c1", ["p-b"], 20m, "USD", FencingToken: 4), Ct);

        Assert.Equal(new PaymentRefundResult.Fenced(), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace, "r", "s"));
        Assert.Equal(order, await marketplace.GetOrderAsync("r", "o-two", Ct));

        // No idempotency record was kept: the same key with a current token refunds for real, not as a replay.
        var current = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k2", "o-two", "c1", ["p-b"], 20m, "USD", FencingToken: 5), Ct);
        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(current).Replayed);
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("r", "o-two", Ct))?.Status);
    }

    [Fact]
    public async Task RefundPaymentsAsync_EqualOrNewerFencingToken_IsAccepted()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(SeedJson.Refunds));

        // One holder makes many calls with the same token; a newer holder's token is higher.
        var first = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k1", "o-two", "c1", ["p-a"], 10m, "USD", FencingToken: 5), Ct);
        var equal = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k2", "o-two", "c1", ["p-b"], 20m, "USD", FencingToken: 5), Ct);
        var newer = await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k1", "o-two", "c1", ["p-a"], 10m, "USD", FencingToken: 6), Ct);

        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(first).Replayed);
        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(equal).Replayed);
        // The token is not part of the idempotency payload: the newer call replays the first refund.
        Assert.True(Assert.IsType<PaymentRefundResult.Refunded>(newer).Replayed);
        Assert.All(await marketplace.GetOrderPaymentsAsync("r", "o-two", Ct), payment => Assert.Equal(PaymentStatus.Refunded, payment.Status));

        // Once 6 was seen, 5 is older.
        Assert.Equal(
            new PaymentRefundResult.Fenced(),
            await marketplace.RefundPaymentsAsync(new PaymentRefund("r", "k1", "o-two", "c1", ["p-a"], 10m, "USD", FencingToken: 5), Ct));
    }

    [Fact]
    public async Task RefundPaymentsAsync_OlderFencingToken_DoesNotReplayAnEarlierRefund()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(
            await marketplace.RefundPaymentsAsync(Acme(fencingToken: 3), Ct)).Replayed);
        // A newer holder calls (refused: the order is cancelled now), which raises the highest token to 4.
        Assert.IsType<PaymentRefundResult.Refused>(await marketplace.RefundPaymentsAsync(Acme(key: "key-2", fencingToken: 4), Ct));
        var snapshot = await SnapshotAsync(marketplace);

        // Same key and payload as the first refund, but the old token: fenced, not replayed.
        var result = await marketplace.RefundPaymentsAsync(Acme(fencingToken: 3), Ct);

        Assert.Equal(new PaymentRefundResult.Fenced(), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        // The idempotency record is intact: a current token still replays it.
        Assert.True(Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(fencingToken: 4), Ct)).Replayed);
    }

    [Fact]
    public async Task RefundPaymentsAsync_NoTokenAfterATokenWasSeen_IsFenced()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        Assert.Equal(
            new PaymentRefundResult.Refused(PaymentRefundRefusal.AmountMismatch),
            await marketplace.RefundPaymentsAsync(Acme(amount: 450.01m, fencingToken: 1), Ct));
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(Acme(), Ct);

        Assert.Equal(new PaymentRefundResult.Fenced(), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(PaymentStatus.OnHold, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public async Task RefundPaymentsAsync_NoTokenEverSeen_RefundsWithoutFencing()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());

        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(), Ct)).Replayed);
        Assert.True(Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(), Ct)).Replayed);
        // A first token is accepted after calls without one.
        Assert.True(Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(fencingToken: 1), Ct)).Replayed);
    }

    [Fact]
    public async Task RefundPaymentsAsync_FencingTokenSpansTenants()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        // globex ord-1002: usr-1002 is the client, pay-1002 is OnHold, 950 USD.
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(
            new PaymentRefund("globex", "key-1", "ord-1002", "usr-1002", ["pay-1002"], 950m, "USD", FencingToken: 10), Ct));
        var snapshot = await SnapshotAsync(marketplace);

        var result = await marketplace.RefundPaymentsAsync(Acme(fencingToken: 9), Ct);

        Assert.Equal(new PaymentRefundResult.Fenced(), result);
        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        Assert.Equal(PaymentStatus.OnHold, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public async Task RefundPaymentsAsync_RefusedCallStillRaisesTheFencingToken()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());

        Assert.Equal(
            new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotFound),
            await marketplace.RefundPaymentsAsync(Acme(orderId: "ord-none", fencingToken: 8), Ct));
        Assert.Equal(new PaymentRefundResult.Fenced(), await marketplace.RefundPaymentsAsync(Acme(fencingToken: 7), Ct));

        Assert.Equal(
            new PaymentRefundResult.Refused(PaymentRefundRefusal.InvalidRequest),
            await marketplace.RefundPaymentsAsync(Acme(amount: 0m, fencingToken: 9), Ct));
        Assert.Equal(new PaymentRefundResult.Fenced(), await marketplace.RefundPaymentsAsync(Acme(fencingToken: 8), Ct));

        Assert.Equal(PaymentStatus.OnHold, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(fencingToken: 9), Ct));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task RefundPaymentsAsync_NonPositiveFencingToken_Throws(long fencingToken)
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var snapshot = await SnapshotAsync(marketplace);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => marketplace.RefundPaymentsAsync(Acme(fencingToken: fencingToken), Ct));

        Assert.Equal(snapshot, await SnapshotAsync(marketplace));
        // No highest token was set: a call without a token still refunds, for real.
        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(), Ct)).Replayed);
    }

    [Fact]
    public async Task RefundPaymentsAsync_NonPositiveFencingToken_DoesNotLowerTheHighestToken()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        Assert.IsType<PaymentRefundResult.Refused>(await marketplace.RefundPaymentsAsync(Acme(amount: 450.01m, fencingToken: 5), Ct));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => marketplace.RefundPaymentsAsync(Acme(fencingToken: 0), Ct));

        Assert.Equal(new PaymentRefundResult.Fenced(), await marketplace.RefundPaymentsAsync(Acme(fencingToken: 4), Ct));
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(Acme(fencingToken: 5), Ct));
    }

    [Fact]
    public async Task RefundPaymentsAsync_ConcurrentCalls_NoOlderTokenSucceedsAfterANewerOne()
    {
        const int Calls = 120;
        const int Tokens = 6;
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.Parse(ManyOrdersSeed(Calls)));
        // Awaited, not blocked on, so no call holds a pool thread while it waits for the start.
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sequence = 0;
        var started = new int[Calls];
        var returned = new int[Calls];

        var calls = Enumerable.Range(0, Calls)
            .Select(index => Task.Run(async () =>
            {
                await start.Task.WaitAsync(Ct);
                var token = (long)(index % Tokens) + 1;
                started[index] = Interlocked.Increment(ref sequence);
                var result = await marketplace.RefundPaymentsAsync(
                    new PaymentRefund("m", $"k-{index}", $"o-{index}", "c1", [$"p-{index}"], 1m, "USD", token), Ct);
                returned[index] = Interlocked.Increment(ref sequence);
                return (Index: index, Token: token, Result: result);
            }, Ct))
            .ToArray();
        start.SetResult();
        var results = await Task.WhenAll(calls);

        // Every order is eligible, so each call either refunded or was fenced.
        Assert.All(results, call => Assert.True(call.Result is PaymentRefundResult.Refunded or PaymentRefundResult.Fenced));
        // Nothing is newer than the highest token: those calls all refunded.
        Assert.All(results.Where(call => call.Token == Tokens), call => Assert.IsType<PaymentRefundResult.Refunded>(call.Result));

        // No call refunded when it started after a call with a newer token had returned.
        foreach (var refunded in results.Where(call => call.Result is PaymentRefundResult.Refunded))
        {
            Assert.DoesNotContain(results, newer => newer.Token > refunded.Token && returned[newer.Index] < started[refunded.Index]);
        }

        // The payments match the results exactly.
        foreach (var call in results)
        {
            var expected = call.Result is PaymentRefundResult.Refunded ? PaymentStatus.Refunded : PaymentStatus.Pending;
            Assert.Equal(expected, (await marketplace.GetPaymentAsync("m", $"p-{call.Index}", Ct))?.Status);
        }

        // Afterwards every older token is fenced.
        Assert.Equal(
            new PaymentRefundResult.Fenced(),
            await marketplace.RefundPaymentsAsync(new PaymentRefund("m", "k-0", "o-0", "c1", ["p-0"], 1m, "USD", Tokens - 1), Ct));
    }

    [Fact]
    public void Eligibility_MatchesIssueRefundRules()
    {
        Assert.Equal([OrderStatus.InProgress, OrderStatus.Delivered, OrderStatus.Disputed], RefundEligibility.OrderStatuses);
        Assert.Equal([PaymentStatus.Pending, PaymentStatus.OnHold], RefundEligibility.PaymentStatuses);
        Assert.Equal([OrderStatus.Disputed], RefundEligibility.ClawbackOrderStatuses);
        Assert.Equal([PaymentStatus.Released], RefundEligibility.ClawbackPaymentStatuses);
        Assert.Same(RefundEligibility.OrderStatuses, RefundEligibility.OrderStatusesFor(PaymentRefundKind.HeldFunds));
        Assert.Same(RefundEligibility.PaymentStatuses, RefundEligibility.PaymentStatusesFor(PaymentRefundKind.HeldFunds));
        Assert.Same(RefundEligibility.ClawbackOrderStatuses, RefundEligibility.OrderStatusesFor(PaymentRefundKind.Clawback));
        Assert.Same(RefundEligibility.ClawbackPaymentStatuses, RefundEligibility.PaymentStatusesFor(PaymentRefundKind.Clawback));
        Assert.Equal([DisputeStatus.Open], RefundEligibility.ClawbackDisputeStatuses);
    }

    private static Dispute EligibilityDispute(string orderId, DisputeStatus status, string openedById = "c1") =>
        new("d-" + orderId, "t", orderId, openedById, "Reason", status, DateTimeOffset.UnixEpoch, null, null);

    [Fact]
    public void HasClawbackDispute_OnlyAnOpenDisputeOnThatOrderOpenedByItsClient()
    {
        Assert.True(RefundEligibility.HasClawbackDispute("o-1", "c1", [EligibilityDispute("o-1", DisputeStatus.Open)]));
        Assert.True(RefundEligibility.HasClawbackDispute(
            "o-1", "c1", [EligibilityDispute("o-1", DisputeStatus.Resolved), EligibilityDispute("o-1", DisputeStatus.Open)]));
        Assert.True(RefundEligibility.HasClawbackDispute(
            "o-1", "c1", [EligibilityDispute("o-1", DisputeStatus.Open, "f1"), EligibilityDispute("o-1", DisputeStatus.Open)]));

        Assert.False(RefundEligibility.HasClawbackDispute("o-1", "c1", []));
        Assert.False(RefundEligibility.HasClawbackDispute("o-1", "c1", [EligibilityDispute("o-1", DisputeStatus.UnderReview)]));
        Assert.False(RefundEligibility.HasClawbackDispute("o-1", "c1", [EligibilityDispute("o-1", DisputeStatus.Resolved)]));
        Assert.False(RefundEligibility.HasClawbackDispute("o-1", "c1", [EligibilityDispute("o-2", DisputeStatus.Open)]));
        // Opened by someone other than the client: the freelancer, or anyone else.
        Assert.False(RefundEligibility.HasClawbackDispute("o-1", "c1", [EligibilityDispute("o-1", DisputeStatus.Open, "f1")]));
        Assert.False(RefundEligibility.HasClawbackDispute("o-1", "c2", [EligibilityDispute("o-1", DisputeStatus.Open)]));
        // Ids compare ordinally and case-sensitively.
        Assert.False(RefundEligibility.HasClawbackDispute("o-1", "c1", [EligibilityDispute("O-1", DisputeStatus.Open)]));
        Assert.False(RefundEligibility.HasClawbackDispute("o-1", "C1", [EligibilityDispute("o-1", DisputeStatus.Open)]));
    }

    [Fact]
    public void HasClawbackDispute_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => RefundEligibility.HasClawbackDispute(null!, "c1", []));
        Assert.Throws<ArgumentNullException>(() => RefundEligibility.HasClawbackDispute("o-1", null!, []));
        Assert.Throws<ArgumentNullException>(() => RefundEligibility.HasClawbackDispute("o-1", "c1", null!));
    }

    [Fact]
    public void Eligibility_UndefinedKind_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundEligibility.OrderStatusesFor((PaymentRefundKind)2));
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundEligibility.PaymentStatusesFor((PaymentRefundKind)(-1)));
    }

    [Fact]
    public void PaymentRefund_DefaultKind_IsHeldFunds()
    {
        Assert.Equal(PaymentRefundKind.HeldFunds, Acme().Kind);
        Assert.Equal(PaymentRefundKind.HeldFunds, default(PaymentRefundKind));
    }

    /// <summary>Tenant <c>m</c>: client c1, and <paramref name="orders"/> Delivered orders o-i, each with one Pending 1 USD payment p-i.</summary>
    private static string ManyOrdersSeed(int orders)
    {
        var orderJson = Enumerable.Range(0, orders).Select(index =>
            $$"""{ "id": "o-{{index}}", "clientId": "c1", "freelancerId": "f1", "title": "Order", "amount": 1, "currency": "USD", "status": "Delivered", "createdAt": "2026-01-10T00:00:00Z", "dueAt": "2026-01-20T00:00:00Z" }""");
        var paymentJson = Enumerable.Range(0, orders).Select(index =>
            $$"""{ "id": "p-{{index}}", "orderId": "o-{{index}}", "amount": 1, "currency": "USD", "status": "Pending", "createdAt": "2026-01-10T00:00:00Z" }""");
        return $$"""
            {
              "tenants": [
                {
                  "tenantId": "m",
                  "users": [
                    { "id": "c1", "displayName": "Client", "role": "Client", "country": "IE", "joinedAt": "2025-01-01T00:00:00Z" },
                    { "id": "f1", "displayName": "Freelancer", "role": "Freelancer", "country": "FR", "joinedAt": "2025-01-01T00:00:00Z" }
                  ],
                  "orders": [{{string.Join(",", orderJson)}}],
                  "payments": [{{string.Join(",", paymentJson)}}],
                  "disputes": []
                }
              ]
            }
            """;
    }

    private static readonly IEqualityComparer<PaymentRefundResult> RefundedComparer = EqualityComparer<PaymentRefundResult>.Create(
        (left, right) => left is PaymentRefundResult.Refunded l && right is PaymentRefundResult.Refunded r
            && l.PaymentIds.SequenceEqual(r.PaymentIds) && l.Amount == r.Amount && l.Currency == r.Currency && l.Replayed == r.Replayed);

    /// <summary>Every payment of the given tenants (the embedded seed's by default), in a comparable form.</summary>
    private static async Task<List<Payment?>> SnapshotAsync(InMemoryMarketplace marketplace, params string[] tenants)
    {
        var snapshot = new List<Payment?>();
        foreach (var tenant in tenants.Length == 0 ? SeedTenants : tenants)
        {
            for (var number = 1001; number <= 1008; number++)
            {
                snapshot.Add(await marketplace.GetPaymentAsync(tenant, $"pay-{number}", Ct));
            }

            foreach (var id in new[] { "p-a", "p-b", "p-released", "p-completed", "p-cancelled", "p-mixed-usd" })
            {
                snapshot.Add(await marketplace.GetPaymentAsync(tenant, id, Ct));
            }
        }

        return snapshot;
    }
}
