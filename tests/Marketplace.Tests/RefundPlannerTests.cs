namespace SupportPilot.Marketplace.Tests;

public class RefundPlannerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    // Order o-1 of client c-1: p-1 (100.00, OnHold) and p-2 (200.00, Pending), both USD. p-3 belongs to o-2.
    private static readonly Order HeldOrder = new("o-1", "t", "c-1", "f-1", "Work", 300.00m, "USD", OrderStatus.Delivered, T0, T0.AddDays(5), null);

    private static readonly Payment P1 = new("p-1", "t", "o-1", 100.00m, "USD", PaymentStatus.OnHold, T0, "Review window", T0.AddDays(7), null, 0m);
    private static readonly Payment P2 = new("p-2", "t", "o-1", 200.00m, "USD", PaymentStatus.Pending, T0.AddMinutes(1), null, null, null, 0m);
    private static readonly Payment P3 = new("p-3", "t", "o-2", 50.00m, "USD", PaymentStatus.OnHold, T0, "Review window", T0.AddDays(7), null, 0m);

    // Order o-9 of client c-1, disputed by its client, with one released payment p-9 (80.00 EUR).
    private static readonly Order DisputedOrder = new("o-9", "t", "c-1", "f-1", "Photos", 80.00m, "EUR", OrderStatus.Disputed, T0, T0.AddDays(5), T0.AddDays(4));
    private static readonly Payment P9 = new("p-9", "t", "o-9", 80.00m, "EUR", PaymentStatus.Released, T0, null, null, T0.AddDays(6), 0m);
    private static readonly Dispute OpenDispute = new("d-9", "t", "o-9", "c-1", "Not as agreed", DisputeStatus.Open, T0.AddDays(7), null, null);

    private static IReadOnlyDictionary<string, Payment> Payments(params Payment[] payments) =>
        payments.ToDictionary(payment => payment.Id, StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, Payment> HeldPayments() => Payments(P1, P2, P3);

    private static PaymentRefund Refund(
        string[]? paymentIds = null,
        decimal amount = 300.00m,
        string currency = "USD",
        string requesterId = "c-1",
        string orderId = "o-1",
        PaymentRefundKind kind = PaymentRefundKind.HeldFunds) =>
        new("t", "key", orderId, requesterId, paymentIds ?? ["p-1", "p-2"], amount, currency, Kind: kind);

    private static PaymentRefund Clawback(decimal amount = 80.00m) =>
        Refund(["p-9"], amount, "EUR", orderId: "o-9", kind: PaymentRefundKind.Clawback);

    public static TheoryData<PaymentRefund> MalformedRefunds() => new()
    {
        Refund(paymentIds: []),
        Refund(paymentIds: ["p-1", " "]),
        Refund(paymentIds: ["p-1", "p-1"]),
        Refund(amount: 0m),
        Refund(amount: -1m),
        Refund(amount: 10.005m),
        Refund(currency: "usd"),
        Refund(currency: "USD\n"),
        Refund(currency: null!),
        Refund(kind: (PaymentRefundKind)7),
    };

    [Theory]
    [MemberData(nameof(MalformedRefunds))]
    public void Plan_Malformed_InvalidRequest(PaymentRefund refund)
    {
        Assert.False(RefundPlanner.IsWellFormed(refund));
        AssertRefused(PaymentRefundRefusal.InvalidRequest, RefundPlanner.Plan(refund, HeldOrder, HeldPayments(), []));
    }

    [Fact]
    public void Plan_MalformedAndOrderMissing_InvalidRequestComesFirst()
    {
        AssertRefused(PaymentRefundRefusal.InvalidRequest, RefundPlanner.Plan(Refund(amount: 0m), null, HeldPayments(), []));
    }

    [Fact]
    public void Plan_NoOrder_OrderNotFound()
    {
        AssertRefused(PaymentRefundRefusal.OrderNotFound, RefundPlanner.Plan(Refund(), null, HeldPayments(), []));
    }

    [Theory]
    [InlineData("f-1")]
    [InlineData("C-1")]
    [InlineData("someone")]
    public void Plan_RequesterNotTheClient_NotClient(string requesterId)
    {
        AssertRefused(PaymentRefundRefusal.NotClient, RefundPlanner.Plan(Refund(requesterId: requesterId), HeldOrder, HeldPayments(), []));
    }

    [Theory]
    [InlineData(OrderStatus.Completed)]
    [InlineData(OrderStatus.Cancelled)]
    public void Plan_HeldFundsOrderNotRefundable_OrderNotRefundable(OrderStatus status)
    {
        AssertRefused(
            PaymentRefundRefusal.OrderNotRefundable,
            RefundPlanner.Plan(Refund(), HeldOrder with { Status = status }, HeldPayments(), []));
    }

    [Fact]
    public void Plan_ClawbackOfOrderNotDisputed_OrderNotRefundable()
    {
        AssertRefused(
            PaymentRefundRefusal.OrderNotRefundable,
            RefundPlanner.Plan(Clawback(), DisputedOrder with { Status = OrderStatus.Delivered }, Payments(P9), [OpenDispute]));
    }

    public static TheoryData<Dispute[]> DisputesThatDoNotAllowAClawback() => new()
    {
        Array.Empty<Dispute>(),
        new[] { OpenDispute with { Status = DisputeStatus.Resolved, ResolvedAt = T0.AddDays(8), Resolution = "Closed" } },
        new[] { OpenDispute with { Status = DisputeStatus.UnderReview } },
        new[] { OpenDispute with { OpenedById = "f-1" } },
        new[] { OpenDispute with { OrderId = "o-1" } },
    };

    [Theory]
    [MemberData(nameof(DisputesThatDoNotAllowAClawback))]
    public void Plan_ClawbackWithoutAnOpenClientDispute_OrderNotRefundable(Dispute[] disputes)
    {
        AssertRefused(PaymentRefundRefusal.OrderNotRefundable, RefundPlanner.Plan(Clawback(), DisputedOrder, Payments(P9), disputes));
    }

    [Fact]
    public void Plan_ClawbackWithAnOpenClientDispute_RefundsTheReleasedPayment()
    {
        var plan = RefundPlanner.Plan(Clawback(), DisputedOrder, Payments(P9), [OpenDispute]);

        Assert.Null(plan.Refusal);
        var changed = Assert.Single(plan.ChangedPayments);
        Assert.Equal(
            P9 with { Status = PaymentStatus.Refunded, ReleasedAt = null, RefundedAmount = 80.00m },
            changed);
        Assert.True(plan.CancelsOrder);
    }

    public static TheoryData<PaymentRefund> PaymentsNotRefundable() => new()
    {
        // Unknown, of another order, released (for held funds), already refunded.
        Refund(paymentIds: ["p-1", "p-404"]),
        Refund(paymentIds: ["p-1", "p-3"], amount: 100.00m),
        Refund(paymentIds: ["p-9"], amount: 80.00m),
    };

    [Theory]
    [MemberData(nameof(PaymentsNotRefundable))]
    public void Plan_PaymentNotRefundable(PaymentRefund refund)
    {
        AssertRefused(
            PaymentRefundRefusal.PaymentNotRefundable,
            RefundPlanner.Plan(refund, HeldOrder, Payments(P1, P2, P3, P9 with { OrderId = "o-1", Currency = "USD" }), []));
    }

    [Fact]
    public void Plan_HeldFundsOfARefundedPayment_PaymentNotRefundable()
    {
        var refunded = P1 with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, RefundedAmount = 100.00m };

        AssertRefused(
            PaymentRefundRefusal.PaymentNotRefundable,
            RefundPlanner.Plan(Refund(["p-1"], 100.00m), HeldOrder, Payments(refunded, P2), []));
    }

    [Fact]
    public void Plan_ClawbackOfAHeldPayment_PaymentNotRefundable()
    {
        var held = P9 with { Status = PaymentStatus.OnHold, HoldReason = "Dispute", ExpectedReleaseAt = T0.AddDays(9), ReleasedAt = null };

        AssertRefused(PaymentRefundRefusal.PaymentNotRefundable, RefundPlanner.Plan(Clawback(), DisputedOrder, Payments(held), [OpenDispute]));
    }

    [Fact]
    public void Plan_RefundCurrencyDiffersFromTheOrder_CurrencyMismatch()
    {
        var euroPayments = Payments(P1 with { Currency = "EUR" }, P2 with { Currency = "EUR" });

        AssertRefused(PaymentRefundRefusal.CurrencyMismatch, RefundPlanner.Plan(Refund(currency: "EUR"), HeldOrder, euroPayments, []));
    }

    [Fact]
    public void Plan_PaymentCurrencyDiffersFromTheRefund_CurrencyMismatch()
    {
        AssertRefused(
            PaymentRefundRefusal.CurrencyMismatch,
            RefundPlanner.Plan(Refund(), HeldOrder, Payments(P1, P2 with { Currency = "EUR" }), []));
    }

    [Theory]
    [InlineData(300.01)]
    [InlineData(1000.00)]
    public void Plan_AmountAboveTheRemainingAmounts_AmountMismatch(decimal amount)
    {
        AssertRefused(PaymentRefundRefusal.AmountMismatch, RefundPlanner.Plan(Refund(amount: amount), HeldOrder, HeldPayments(), []));
    }

    [Fact]
    public void Plan_AmountAboveThePartlyRefundedRemainder_AmountMismatch()
    {
        // p-1 has 40.00 left and p-2 200.00: 240.01 is too much.
        var partly = Payments(P1 with { RefundedAmount = 60.00m }, P2);

        AssertRefused(PaymentRefundRefusal.AmountMismatch, RefundPlanner.Plan(Refund(amount: 240.01m), HeldOrder, partly, []));
    }

    [Fact]
    public void Plan_FullAmount_RefundsEveryPaymentAndCancelsTheOrder()
    {
        var plan = RefundPlanner.Plan(Refund(), HeldOrder, HeldPayments(), []);

        Assert.Null(plan.Refusal);
        Assert.Equal(
            [
                P1 with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, RefundedAmount = 100.00m },
                P2 with { Status = PaymentStatus.Refunded, RefundedAmount = 200.00m },
            ],
            plan.ChangedPayments);
        Assert.True(plan.CancelsOrder);
    }

    [Fact]
    public void Plan_PartialAmount_FillsInTheListedOrder()
    {
        // Listed p-2 first: p-2 takes its whole 200.00, then p-1 takes the remaining 50.00 and keeps its status.
        var plan = RefundPlanner.Plan(Refund(["p-2", "p-1"], 250.00m), HeldOrder, HeldPayments(), []);

        Assert.Null(plan.Refusal);
        Assert.Equal(
            [
                P2 with { Status = PaymentStatus.Refunded, RefundedAmount = 200.00m },
                P1 with { RefundedAmount = 50.00m },
            ],
            plan.ChangedPayments);
        Assert.False(plan.CancelsOrder);
    }

    [Fact]
    public void Plan_PartialAmountCoveredByTheFirstPayment_LeavesTheOthersOut()
    {
        var plan = RefundPlanner.Plan(Refund(["p-1", "p-2"], 60.00m), HeldOrder, HeldPayments(), []);

        Assert.Equal([P1 with { RefundedAmount = 60.00m }], plan.ChangedPayments);
        Assert.False(plan.CancelsOrder);
    }

    [Fact]
    public void Plan_PartlyRefundedPayment_TakesOnlyItsRemainder()
    {
        // p-1 was refunded 60.00 earlier: it gives its remaining 40.00 and p-2 the other 200.00.
        var partly = Payments(P1 with { RefundedAmount = 60.00m }, P2);

        var plan = RefundPlanner.Plan(Refund(["p-1", "p-2"], 240.00m), HeldOrder, partly, []);

        Assert.Equal(
            [
                P1 with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, RefundedAmount = 100.00m },
                P2 with { Status = PaymentStatus.Refunded, RefundedAmount = 200.00m },
            ],
            plan.ChangedPayments);
        Assert.True(plan.CancelsOrder);
    }

    [Fact]
    public void Plan_SomePaymentsOfTheOrderNotListed_DoesNotCancelTheOrder()
    {
        var plan = RefundPlanner.Plan(Refund(["p-1"], 100.00m), HeldOrder, HeldPayments(), []);

        Assert.Equal(
            [P1 with { Status = PaymentStatus.Refunded, HoldReason = null, ExpectedReleaseAt = null, RefundedAmount = 100.00m }],
            plan.ChangedPayments);
        Assert.False(plan.CancelsOrder);
    }

    [Fact]
    public void Plan_UnlistedPaymentsAlreadyRefunded_CancelsTheOrder()
    {
        var refundedP2 = P2 with { Status = PaymentStatus.Refunded, RefundedAmount = 200.00m };

        var plan = RefundPlanner.Plan(Refund(["p-1"], 100.00m), HeldOrder, Payments(P1, refundedP2, P3), []);

        Assert.True(plan.CancelsOrder);
    }

    [Fact]
    public void Plan_ChangesNothingItWasGiven()
    {
        var payments = HeldPayments();

        RefundPlanner.Plan(Refund(), HeldOrder, payments, []);

        Assert.Equal(P1, payments["p-1"]);
        Assert.Equal(P2, payments["p-2"]);
    }

    [Fact]
    public void SamePayload_ComparesEverythingButTheFencingToken()
    {
        var refund = Refund();

        Assert.True(RefundIdempotency.SamePayload(refund, refund with { FencingToken = 9, IdempotencyKey = "other" }));
        Assert.False(RefundIdempotency.SamePayload(refund, refund with { OrderId = "o-2" }));
        Assert.False(RefundIdempotency.SamePayload(refund, refund with { RequesterId = "c-2" }));
        Assert.False(RefundIdempotency.SamePayload(refund, refund with { PaymentIds = ["p-2", "p-1"] }));
        Assert.False(RefundIdempotency.SamePayload(refund, refund with { Amount = 299.99m }));
        Assert.False(RefundIdempotency.SamePayload(refund, refund with { Currency = "EUR" }));
        Assert.False(RefundIdempotency.SamePayload(refund, refund with { Kind = PaymentRefundKind.Clawback }));
    }

    private static void AssertRefused(PaymentRefundRefusal expected, RefundPlan plan)
    {
        Assert.Equal(expected, plan.Refusal);
        Assert.Empty(plan.ChangedPayments);
        Assert.False(plan.CancelsOrder);
    }
}
