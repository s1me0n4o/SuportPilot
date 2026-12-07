using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using SupportPilot.Marketplace;
using SupportPilot.McpServer.Context;
using SupportPilot.McpServer.Tools;

namespace SupportPilot.McpServer.Tests.Tools;

public class MarketplaceWriteToolsTests
{
    private const string Reason = "The delivered logo does not match the brief.";
    private const string StubTenant = "acme";
    private const string StubClient = "usr-client";
    private const string StubFreelancer = "usr-freelancer";
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-01T10:00:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (MarketplaceWriteTools Tools, FakeMarketplaceReader Reader, CapturingLogger<MarketplaceWriteTools> Logger) Create(
        string tenantId = "acme", string requesterId = "usr-1001", IMarketplaceReader? inner = null)
    {
        var reader = new FakeMarketplaceReader(inner);
        var logger = new CapturingLogger<MarketplaceWriteTools>();
        return (new MarketplaceWriteTools(reader, new TicketContext(tenantId, requesterId), logger), reader, logger);
    }

    private static (MarketplaceWriteTools Tools, FakeMarketplaceReader Reader, CapturingLogger<MarketplaceWriteTools> Logger) CreateStub(
        Order order, params Payment[] payments) =>
        Create(StubTenant, StubClient, new StubMarketplaceReader(StubTenant, [order], payments));

    private static (MarketplaceWriteTools Tools, FakeMarketplaceReader Reader, CapturingLogger<MarketplaceWriteTools> Logger) CreateStub(
        IReadOnlyList<Order> orders, IReadOnlyList<Dispute> disputes, params Payment[] payments) =>
        Create(StubTenant, StubClient, new StubMarketplaceReader(StubTenant, orders, payments, disputes));

    private static Dispute StubDispute(
        DisputeStatus status = DisputeStatus.Open, string orderId = "ord-stub", string openedById = StubClient) =>
        new("dsp-stub-" + orderId + "-" + openedById, StubTenant, orderId, openedById, "Not as agreed.", status, T0.AddDays(11),
            status == DisputeStatus.Resolved ? T0.AddDays(12) : null,
            status == DisputeStatus.Resolved ? "Resolved." : null);

    private static Order StubOrder(OrderStatus status = OrderStatus.InProgress, string currency = "USD") =>
        new("ord-stub", StubTenant, StubClient, StubFreelancer, "Stub order", 500m, currency, status, T0, T0.AddDays(14), null);

    private static Payment StubPayment(
        string id, decimal amount, PaymentStatus status, int minutes, string currency = "USD", decimal? refundedAmount = null) =>
        new(id, StubTenant, "ord-stub", amount, currency, status, T0.AddMinutes(minutes),
            status == PaymentStatus.OnHold ? "Held." : null,
            status == PaymentStatus.OnHold ? T0.AddDays(7) : null,
            status == PaymentStatus.Released ? T0.AddDays(10) : null,
            refundedAmount ?? (status == PaymentStatus.Refunded ? amount : 0m));

    private static JsonElement Json(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        using var document = JsonDocument.Parse(ToolResultText.Of(result));
        return document.RootElement.Clone();
    }

    private static void AssertError(CallToolResult result, string expectedText)
    {
        Assert.True(result.IsError);
        Assert.Equal(expectedText, ToolResultText.Of(result));
    }

    [Fact]
    public async Task IssueRefund_ClientOfEligibleOrder_ReturnsPendingApprovalProposal()
    {
        var (tools, reader, logger) = Create();

        var result = await tools.IssueRefundAsync("ord-1001", "  " + Reason + "\n ", Ct);

        var json = Json(result);
        Assert.Equal(
            ["status", "kind", "orderId", "paymentIds", "amount", "currency", "reason", "message"],
            json.EnumerateObject().Select(property => property.Name));
        Assert.Equal("PendingApproval", json.GetProperty("status").GetString());
        Assert.Equal("refund", json.GetProperty("kind").GetString());
        Assert.Equal("ord-1001", json.GetProperty("orderId").GetString());
        Assert.Equal(["pay-1001"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(450.00m, json.GetProperty("amount").GetDecimal());
        Assert.Equal("USD", json.GetProperty("currency").GetString());
        Assert.Equal(Reason, json.GetProperty("reason").GetString());
        Assert.Equal("No money has moved. A human must approve this refund before it is issued.", json.GetProperty("message").GetString());
        Assert.DoesNotContain("tenant", ToolResultText.Of(result), StringComparison.OrdinalIgnoreCase);

        Assert.Equal([nameof(reader.GetOrderAsync), nameof(reader.GetOrderPaymentsAsync)], reader.Calls);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("issue_refund", entry.Message);
        Assert.Contains("acme", entry.Message);
        Assert.Contains("proposed", entry.Message);
        Assert.DoesNotContain("proposed_clawback", entry.Message);
        Assert.DoesNotContain("ord-1001", entry.Message);
        LogAssert.DoesNotContainNumber("450", entry.Message);
        Assert.DoesNotContain("logo", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IssueRefund_DisputedOrderWithOnlyReleasedPayments_ProposesClawback()
    {
        // Seed acme ord-1008: Disputed (dsp-1003 open), client usr-1003, pay-1008 Released, 250.00 EUR.
        var (tools, reader, logger) = Create(requesterId: "usr-1003");

        var result = await tools.IssueRefundAsync("ord-1008", Reason, Ct);

        var json = Json(result);
        Assert.Equal(
            ["status", "kind", "orderId", "paymentIds", "amount", "currency", "reason", "message"],
            json.EnumerateObject().Select(property => property.Name));
        Assert.Equal("PendingApproval", json.GetProperty("status").GetString());
        Assert.Equal("clawback", json.GetProperty("kind").GetString());
        Assert.Equal("ord-1008", json.GetProperty("orderId").GetString());
        Assert.Equal(["pay-1008"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(250.00m, json.GetProperty("amount").GetDecimal());
        Assert.Equal("EUR", json.GetProperty("currency").GetString());
        Assert.Equal(Reason, json.GetProperty("reason").GetString());
        Assert.Equal(MarketplaceWriteTools.ClawbackProposalMessage, json.GetProperty("message").GetString());
        Assert.Equal(
            "No money has moved. This payment was already released to the freelancer, so two human approvers must approve taking it back before any refund is issued.",
            MarketplaceWriteTools.ClawbackProposalMessage);

        // The open dispute dsp-1003 comes from the client's history.
        Assert.Equal(
            [nameof(reader.GetOrderAsync), nameof(reader.GetOrderPaymentsAsync), nameof(reader.GetUserHistoryAsync)],
            reader.Calls);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("proposed_clawback", entry.Message);
        Assert.Contains("acme", entry.Message);
        Assert.DoesNotContain("ord-1008", entry.Message);
        LogAssert.DoesNotContainNumber("250", entry.Message);
        Assert.DoesNotContain("logo", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IssueRefund_ClawbackSeed_Ord1008HasItsOpenDisputeDsp1003()
    {
        // The seed keeps ord-1008 eligible: Disputed, only Released payments, and the Open dispute dsp-1003 on it.
        var reader = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());

        var order = await reader.GetOrderAsync("acme", "ord-1008", Ct);
        var history = await reader.GetUserHistoryAsync("acme", "usr-1003", Ct);

        Assert.Equal(OrderStatus.Disputed, order?.Status);
        Assert.All(await reader.GetOrderPaymentsAsync("acme", "ord-1008", Ct), payment => Assert.Equal(PaymentStatus.Released, payment.Status));
        var dispute = Assert.Single(history!.Disputes, dispute => dispute.OrderId == "ord-1008");
        Assert.Equal(("dsp-1003", DisputeStatus.Open), (dispute.Id, dispute.Status));
        // dsp-1003 was opened by the order's client.
        Assert.Equal(order!.ClientId, dispute.OpenedById);
        Assert.True(RefundEligibility.HasClawbackDispute("ord-1008", order.ClientId, history.Disputes));
    }

    public static TheoryData<string, DisputeStatus?, string> DisputesThatDoNotAllowAClawback() => new()
    {
        // No dispute record at all, though the order is Disputed.
        { "none", null, "ord-stub" },
        // A dispute record on the order that is no longer Open.
        { "under-review", DisputeStatus.UnderReview, "ord-stub" },
        { "resolved", DisputeStatus.Resolved, "ord-stub" },
        // An Open dispute, but on another order of the same client.
        { "other-order", DisputeStatus.Open, "ord-other" },
    };

    [Theory]
    [MemberData(nameof(DisputesThatDoNotAllowAClawback))]
    public async Task IssueRefund_DisputedOrderWithoutAnOpenDisputeRecord_NotRefundable(
        string name, DisputeStatus? disputeStatus, string disputedOrderId)
    {
        Assert.NotEmpty(name);
        var other = StubOrder(OrderStatus.Disputed) with { Id = "ord-other" };
        Dispute[] disputes = disputeStatus is { } status ? [StubDispute(status, disputedOrderId)] : [];
        var (tools, reader, logger) = CreateStub(
            [StubOrder(OrderStatus.Disputed), other],
            disputes,
            StubPayment("pay-a", 100m, PaymentStatus.Released, 10));

        var result = await tools.IssueRefundAsync("ord-stub", Reason, Ct);

        // The same answer as any other ineligible order.
        AssertError(result, MarketplaceWriteTools.NotRefundableMessage);
        Assert.Contains(nameof(reader.GetUserHistoryAsync), reader.Calls);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("not_refundable", entry.Message);
        Assert.DoesNotContain("proposed", entry.Message);
    }

    [Theory]
    // The order's freelancer opened the Open dispute.
    [InlineData(StubFreelancer)]
    // Someone who is neither party opened it.
    [InlineData("usr-stranger")]
    public async Task IssueRefund_OpenDisputeNotOpenedByTheClient_NotRefundable(string openedById)
    {
        var (tools, reader, logger) = CreateStub(
            [StubOrder(OrderStatus.Disputed)],
            [StubDispute(DisputeStatus.Open, openedById: openedById)],
            StubPayment("pay-a", 100m, PaymentStatus.Released, 10));

        var result = await tools.IssueRefundAsync("ord-stub", Reason, Ct);

        AssertError(result, MarketplaceWriteTools.NotRefundableMessage);
        Assert.Contains(nameof(reader.GetUserHistoryAsync), reader.Calls);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("not_refundable", entry.Message);
    }

    [Fact]
    public async Task IssueRefund_OpenDisputesOfBothParties_TheClientsAllowsAClawback()
    {
        var (tools, _, _) = CreateStub(
            [StubOrder(OrderStatus.Disputed)],
            [StubDispute(DisputeStatus.Open, openedById: StubFreelancer), StubDispute(DisputeStatus.Open)],
            StubPayment("pay-a", 100m, PaymentStatus.Released, 10));

        var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

        Assert.Equal("clawback", json.GetProperty("kind").GetString());
        Assert.Equal(["pay-a"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
    }

    [Fact]
    public async Task IssueRefund_DisputeOnAnotherOrder_OnlyThatOrderGetsAClawback()
    {
        // Control for the "other-order" case: the Open dispute does allow a clawback of the order it is on.
        var other = StubOrder(OrderStatus.Disputed) with { Id = "ord-other" };
        var (tools, _, _) = CreateStub(
            [StubOrder(OrderStatus.Disputed), other],
            [StubDispute(DisputeStatus.Open, "ord-other")],
            StubPayment("pay-a", 100m, PaymentStatus.Released, 10) with { OrderId = "ord-other" });

        var json = Json(await tools.IssueRefundAsync("ord-other", Reason, Ct));

        Assert.Equal("clawback", json.GetProperty("kind").GetString());
        Assert.Equal(["pay-a"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
    }

    [Fact]
    public async Task IssueRefund_ClawbackHistoryReadFails_ReturnsBackendError()
    {
        var (tools, reader, logger) = Create(requesterId: "usr-1003");
        reader.ThrowOnCall = new InvalidOperationException("db secret detail");
        reader.ThrowOnlyOn = nameof(reader.GetUserHistoryAsync);

        var result = await tools.IssueRefundAsync("ord-1008", Reason, Ct);

        AssertError(result, MarketplaceWriteTools.BackendErrorMessage);
        Assert.DoesNotContain("db secret detail", ToolResultText.Of(result));
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("backend_error", entry.Message);
        Assert.DoesNotContain("ord-1008", entry.Message);
    }

    [Fact]
    public async Task IssueRefund_DisputedOrderWithoutReleasedPayments_DoesNotReadTheHistory()
    {
        var (tools, reader, _) = CreateStub(
            [StubOrder(OrderStatus.Disputed)],
            [StubDispute()],
            StubPayment("pay-a", 100m, PaymentStatus.Refunded, 10));

        AssertError(await tools.IssueRefundAsync("ord-stub", Reason, Ct), MarketplaceWriteTools.NotRefundableMessage);
        Assert.DoesNotContain(nameof(reader.GetUserHistoryAsync), reader.Calls);
    }

    [Fact]
    public async Task IssueRefund_ClawbackListsReleasedPaymentsOldestFirst()
    {
        var (tools, _, _) = CreateStub(
            [StubOrder(OrderStatus.Disputed)],
            [StubDispute()],
            StubPayment("pay-c", 25.50m, PaymentStatus.Released, 30),
            StubPayment("pay-a", 100m, PaymentStatus.Released, 10),
            StubPayment("pay-b", 10m, PaymentStatus.Refunded, 20));

        var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

        Assert.Equal("clawback", json.GetProperty("kind").GetString());
        Assert.Equal(["pay-a", "pay-c"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(125.50m, json.GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task IssueRefund_HeldPaymentsPreferredOverReleased()
    {
        // A Disputed order with both a held and a released payment: only the held one is proposed, as a refund.
        var (tools, _, logger) = CreateStub(
            StubOrder(OrderStatus.Disputed),
            StubPayment("pay-released", 200m, PaymentStatus.Released, 10),
            StubPayment("pay-held", 80m, PaymentStatus.OnHold, 20));

        var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

        Assert.Equal("refund", json.GetProperty("kind").GetString());
        Assert.Equal(["pay-held"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(80m, json.GetProperty("amount").GetDecimal());
        Assert.Equal(MarketplaceWriteTools.ProposalMessage, json.GetProperty("message").GetString());
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("proposed_clawback"));
    }

    [Fact]
    public async Task IssueRefund_PartlyRefundedHeldPayment_ProposesTheRemainder()
    {
        var (tools, _, _) = CreateStub(
            StubOrder(OrderStatus.Delivered),
            StubPayment("pay-held", 450.00m, PaymentStatus.OnHold, 10, refundedAmount: 200.00m));

        var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

        Assert.Equal("PendingApproval", json.GetProperty("status").GetString());
        Assert.Equal("refund", json.GetProperty("kind").GetString());
        Assert.Equal(["pay-held"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(250.00m, json.GetProperty("amount").GetDecimal());
        Assert.Equal("USD", json.GetProperty("currency").GetString());
        Assert.Equal(MarketplaceWriteTools.ProposalMessage, json.GetProperty("message").GetString());
    }

    [Fact]
    public async Task IssueRefund_MixedPartlyRefundedPayments_SumsTheRemainders()
    {
        var (tools, _, _) = CreateStub(
            StubOrder(),
            StubPayment("pay-untouched", 200.00m, PaymentStatus.Pending, 20),
            StubPayment("pay-partial", 300.00m, PaymentStatus.OnHold, 10, refundedAmount: 100.00m));

        var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

        Assert.Equal("refund", json.GetProperty("kind").GetString());
        Assert.Equal(["pay-partial", "pay-untouched"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(400.00m, json.GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task IssueRefund_PartlyClawedBackReleasedPayment_ProposesTheRemainder()
    {
        var (tools, _, logger) = CreateStub(
            [StubOrder(OrderStatus.Disputed)],
            [StubDispute()],
            StubPayment("pay-released", 600.00m, PaymentStatus.Released, 10, refundedAmount: 250.00m));

        var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

        Assert.Equal("clawback", json.GetProperty("kind").GetString());
        Assert.Equal(["pay-released"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(350.00m, json.GetProperty("amount").GetDecimal());
        Assert.Equal(MarketplaceWriteTools.ClawbackProposalMessage, json.GetProperty("message").GetString());
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("proposed_clawback"));
    }

    public static TheoryData<string> NothingLeftCases() => new() { "only-payment", "held-empty-clawback", "one-of-two" };

    [Theory]
    [MemberData(nameof(NothingLeftCases))]
    public async Task IssueRefund_PaymentWithNothingLeft_IsNotProposed(string scenario)
    {
        // A status-eligible payment with RemainingAmount 0 breaks Payment's invariant; it is left out all the same.
        var emptyHeld = StubPayment("pay-empty", 300.00m, PaymentStatus.OnHold, 10, refundedAmount: 300.00m);
        switch (scenario)
        {
            case "only-payment":
            {
                var (tools, _, logger) = CreateStub(StubOrder(), emptyHeld);

                var result = await tools.IssueRefundAsync("ord-stub", Reason, Ct);

                AssertError(result, MarketplaceWriteTools.NotRefundableMessage);
                Assert.Contains(logger.Entries, entry => entry.Message.Contains("not_refundable"));
                break;
            }

            case "held-empty-clawback":
            {
                // The held payment has nothing left, so the order counts as having no held payment: clawback.
                var (tools, _, _) = CreateStub(
                    [StubOrder(OrderStatus.Disputed)],
                    [StubDispute()],
                    emptyHeld,
                    StubPayment("pay-released", 600.00m, PaymentStatus.Released, 20, refundedAmount: 100.00m),
                    StubPayment("pay-released-empty", 50.00m, PaymentStatus.Released, 30, refundedAmount: 50.00m));

                var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

                Assert.Equal("clawback", json.GetProperty("kind").GetString());
                Assert.Equal(["pay-released"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
                Assert.Equal(500.00m, json.GetProperty("amount").GetDecimal());
                break;
            }

            case "one-of-two":
            {
                var (tools, _, _) = CreateStub(
                    StubOrder(),
                    emptyHeld,
                    StubPayment("pay-pending", 120.00m, PaymentStatus.Pending, 20));

                var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

                Assert.Equal(["pay-pending"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
                Assert.Equal(120.00m, json.GetProperty("amount").GetDecimal());
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }

    [Fact]
    public async Task IssueRefund_DisputedOrderReleasedPaymentWithNothingLeft_NotRefundable()
    {
        var (tools, reader, _) = CreateStub(
            [StubOrder(OrderStatus.Disputed)],
            [StubDispute()],
            StubPayment("pay-released", 600.00m, PaymentStatus.Released, 10, refundedAmount: 600.00m));

        var result = await tools.IssueRefundAsync("ord-stub", Reason, Ct);

        AssertError(result, MarketplaceWriteTools.NotRefundableMessage);
        Assert.DoesNotContain(nameof(reader.GetUserHistoryAsync), reader.Calls);
    }

    [Fact]
    public void IssueRefund_DescriptionSaysTheRemainderIsProposed()
    {
        var method = typeof(MarketplaceWriteTools).GetMethod(nameof(MarketplaceWriteTools.IssueRefundAsync))!;
        var description = method.GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.Contains("that has not been refunded yet", description);
        Assert.Contains("the part of the released payments not refunded yet", description);
        Assert.Contains("never chosen", description);
    }

    [Fact]
    public async Task IssueRefund_CompletedOrderReleasedPayment_NotRefundable()
    {
        // Seed acme ord-1002: Completed, pay-1002 Released. No open dispute, so no clawback.
        var (tools, _, logger) = Create();

        var result = await tools.IssueRefundAsync("ord-1002", Reason, Ct);

        AssertError(result, MarketplaceWriteTools.NotRefundableMessage);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("not_refundable"));
    }

    [Theory]
    [InlineData(OrderStatus.InProgress)]
    [InlineData(OrderStatus.Delivered)]
    public async Task IssueRefund_ReleasedPaymentWithoutDispute_NotRefundable(OrderStatus status)
    {
        var (tools, _, _) = CreateStub(StubOrder(status), StubPayment("pay-a", 100m, PaymentStatus.Released, 10));

        AssertError(await tools.IssueRefundAsync("ord-stub", Reason, Ct), MarketplaceWriteTools.NotRefundableMessage);
    }

    [Fact]
    public async Task IssueRefund_ClawbackFreelancer_IsRejected()
    {
        // usr-2001 is the freelancer of acme ord-1008.
        var (tools, reader, logger) = Create(requesterId: "usr-2001");

        var result = await tools.IssueRefundAsync("ord-1008", Reason, Ct);

        AssertError(result, MarketplaceWriteTools.NotClientMessage);
        Assert.DoesNotContain(nameof(reader.GetOrderPaymentsAsync), reader.Calls);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("not_client"));
    }

    [Fact]
    public async Task IssueRefund_ClawbackOfAnotherClientsOrder_IsNotFound()
    {
        // usr-1001 is no party to ord-1008.
        var (tools, _, _) = Create(requesterId: "usr-1001");

        AssertError(await tools.IssueRefundAsync("ord-1008", Reason, Ct), MarketplaceWriteTools.OrderNotFoundMessage);
    }

    [Fact]
    public async Task IssueRefund_ClawbackMixedCurrency_NotRefundable()
    {
        var (tools, _, logger) = CreateStub(
            [StubOrder(OrderStatus.Disputed, "USD")],
            [StubDispute()],
            StubPayment("pay-a", 100m, PaymentStatus.Released, 10),
            StubPayment("pay-b", 100m, PaymentStatus.Released, 20, "EUR"));

        var result = await tools.IssueRefundAsync("ord-stub", Reason, Ct);

        AssertError(result, MarketplaceWriteTools.NotRefundableMessage);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("not_refundable"));
    }

    [Fact]
    public async Task IssueRefund_ClawbackPaymentsReadFails_ReturnsBackendError()
    {
        var (tools, reader, logger) = Create(requesterId: "usr-1003");
        reader.ThrowOnCall = new InvalidOperationException("db secret detail");
        reader.ThrowOnlyOn = nameof(reader.GetOrderPaymentsAsync);

        var result = await tools.IssueRefundAsync("ord-1008", Reason, Ct);

        AssertError(result, MarketplaceWriteTools.BackendErrorMessage);
        Assert.DoesNotContain("db secret detail", ToolResultText.Of(result));
        Assert.Equal([nameof(reader.GetOrderAsync), nameof(reader.GetOrderPaymentsAsync)], reader.Calls);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("backend_error", entry.Message);
        Assert.DoesNotContain("ord-1008", entry.Message);
    }

    [Fact]
    public void RefundKinds_AreTheFixedStrings()
    {
        Assert.Equal("refund", MarketplaceWriteTools.RefundKind);
        Assert.Equal("clawback", MarketplaceWriteTools.ClawbackKind);
    }

    [Fact]
    public async Task IssueRefund_SumsOnlyPendingAndOnHoldPayments()
    {
        // Listed out of order: the proposal lists eligible payments oldest first.
        var (tools, _, _) = CreateStub(
            StubOrder(),
            StubPayment("pay-c", 25.50m, PaymentStatus.OnHold, 30),
            StubPayment("pay-b", 50m, PaymentStatus.Released, 20),
            StubPayment("pay-a", 100m, PaymentStatus.Pending, 10),
            StubPayment("pay-d", 10m, PaymentStatus.Refunded, 40));

        var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

        Assert.Equal(["pay-a", "pay-c"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(125.50m, json.GetProperty("amount").GetDecimal());
        Assert.Equal("USD", json.GetProperty("currency").GetString());
    }

    [Theory]
    [InlineData("ord-1003")] // acme order between usr-1002 and usr-2001
    [InlineData("ord-1006")] // exists only in globex
    [InlineData("ord-9999")] // unknown
    public async Task IssueRefund_UnknownOtherTenantOrNonParty_ReturnSameNotFound(string orderId)
    {
        var (tools, reader, logger) = Create();

        var result = await tools.IssueRefundAsync(orderId, Reason, Ct);

        AssertError(result, MarketplaceReadTools.OrderNotFoundMessage);
        Assert.Equal("Order not found.", ToolResultText.Of(result));
        Assert.DoesNotContain(nameof(reader.GetOrderPaymentsAsync), reader.Calls);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("not_found"));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains(orderId));
    }

    [Fact]
    public async Task IssueRefund_Freelancer_IsRejected()
    {
        var (tools, reader, logger) = Create(requesterId: "usr-2001");

        var result = await tools.IssueRefundAsync("ord-1001", Reason, Ct);

        AssertError(result, "Only the client of this order can request a refund.");
        Assert.Equal(MarketplaceWriteTools.NotClientMessage, ToolResultText.Of(result));
        Assert.DoesNotContain(nameof(reader.GetOrderPaymentsAsync), reader.Calls);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("not_client"));
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("cancelled")]
    [InlineData("no eligible payment")]
    [InlineData("no payments")]
    [InlineData("eligible payment in another currency")]
    public async Task IssueRefund_IneligibleOrder_IsNotRefundable(string description)
    {
        var (tools, _, logger) = description switch
        {
            "completed" => Create(), // seed ord-1002: Completed, its payment Released
            "cancelled" => Create(), // seed ord-1005: Cancelled, its payment Refunded
            "no eligible payment" => CreateStub(
                StubOrder(OrderStatus.Delivered),
                StubPayment("pay-a", 100m, PaymentStatus.Released, 10),
                StubPayment("pay-b", 100m, PaymentStatus.Refunded, 20)),
            "no payments" => CreateStub(StubOrder(OrderStatus.Disputed)),
            "eligible payment in another currency" => CreateStub(
                StubOrder(OrderStatus.InProgress, "USD"),
                StubPayment("pay-a", 100m, PaymentStatus.Pending, 10),
                StubPayment("pay-b", 100m, PaymentStatus.OnHold, 20, "EUR")),
            _ => throw new ArgumentOutOfRangeException(nameof(description)),
        };
        var orderId = description switch
        {
            "completed" => "ord-1002",
            "cancelled" => "ord-1005",
            _ => "ord-stub",
        };

        var result = await tools.IssueRefundAsync(orderId, Reason, Ct);

        AssertError(result, "This order has no payment that can be refunded through support. A human will review the request.");
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("not_refundable"));
    }

    [Theory]
    [InlineData(OrderStatus.InProgress)]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Disputed)]
    public async Task IssueRefund_RefundableOrderStatuses_AreProposed(OrderStatus status)
    {
        var (tools, _, _) = CreateStub(StubOrder(status), StubPayment("pay-a", 80m, PaymentStatus.OnHold, 10));

        var json = Json(await tools.IssueRefundAsync("ord-stub", Reason, Ct));

        Assert.Equal(80m, json.GetProperty("amount").GetDecimal());
    }

    public static TheoryData<string?, string?, string> InvalidArguments() => new()
    {
        { null, Reason, MarketplaceWriteTools.InvalidOrderIdMessage },
        { "", Reason, MarketplaceWriteTools.InvalidOrderIdMessage },
        { new string('a', 101), Reason, MarketplaceWriteTools.InvalidOrderIdMessage },
        { "ord 1", Reason, MarketplaceWriteTools.InvalidOrderIdMessage },
        { "ord-1001\n", Reason, MarketplaceWriteTools.InvalidOrderIdMessage },
        { "../ord", Reason, MarketplaceWriteTools.InvalidOrderIdMessage },
        { "ord-1001", null, MarketplaceWriteTools.InvalidReasonMessage },
        { "ord-1001", "", MarketplaceWriteTools.InvalidReasonMessage },
        { "ord-1001", " \n\t ", MarketplaceWriteTools.InvalidReasonMessage },
        { "ord-1001", new string('r', 501), MarketplaceWriteTools.InvalidReasonMessage },
        { "ord-1001", "Refund me\u0007 now", MarketplaceWriteTools.InvalidReasonMessage },
        { "ord-1001", "Refund me\r\nnow", MarketplaceWriteTools.InvalidReasonMessage },
        { "ord-1001", "Refund me\tnow", MarketplaceWriteTools.InvalidReasonMessage },
        { "ord-1001", "Refund me\u0000now", MarketplaceWriteTools.InvalidReasonMessage },
        { "ord-1001", "Refund me\u001bnow", MarketplaceWriteTools.InvalidReasonMessage },
    };

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    public async Task IssueRefund_InvalidArguments_AreRejected(string? orderId, string? reason, string expectedMessage)
    {
        var (tools, reader, logger) = Create();

        var result = await tools.IssueRefundAsync(orderId!, reason!, Ct);

        AssertError(result, expectedMessage);
        var text = ToolResultText.Of(result);
        if (!string.IsNullOrWhiteSpace(orderId) && orderId != "ord-1001")
        {
            Assert.DoesNotContain(orderId, text);
        }

        if (!string.IsNullOrWhiteSpace(reason))
        {
            Assert.DoesNotContain(reason.Trim(), text);
        }

        Assert.Empty(reader.Calls);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("invalid_argument", entry.Message);
    }

    [Fact]
    public void InvalidReasonMessage_IsTheFixedText()
    {
        Assert.Equal("The reason is not valid. Give a short reason of at most 500 characters.", MarketplaceWriteTools.InvalidReasonMessage);
        Assert.Equal("The orderId is not valid.", MarketplaceWriteTools.InvalidOrderIdMessage);
    }

    [Theory]
    [InlineData(500, "")]
    [InlineData(500, "   ")]
    [InlineData(1, "")]
    public async Task IssueRefund_ReasonUpTo500CharactersAfterTrimming_IsAccepted(int length, string padding)
    {
        var (tools, _, _) = Create();
        var reason = padding + new string('r', length) + padding;

        var json = Json(await tools.IssueRefundAsync("ord-1001", reason, Ct));

        Assert.Equal(new string('r', length), json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task IssueRefund_ReasonWithLineFeed_IsAccepted()
    {
        var (tools, _, _) = Create();

        var json = Json(await tools.IssueRefundAsync("ord-1001", "Late delivery.\nWrong colours.", Ct));

        Assert.Equal("Late delivery.\nWrong colours.", json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task IssueRefund_BackendFailure_ReturnsFixedError()
    {
        var (tools, reader, logger) = Create();
        reader.ThrowOnCall = new InvalidOperationException("db secret detail");

        var result = await tools.IssueRefundAsync("ord-1001", Reason, Ct);

        AssertError(result, "The marketplace backend is unavailable. Try again later or escalate.");
        var text = ToolResultText.Of(result);
        Assert.DoesNotContain("db secret detail", text);
        Assert.DoesNotContain(nameof(InvalidOperationException), text);

        var entry = Assert.Single(logger.Entries);
        Assert.True(entry.Level >= LogLevel.Warning);
        Assert.Contains("issue_refund", entry.Message);
        Assert.Contains("backend_error", entry.Message);
        Assert.Contains(typeof(InvalidOperationException).FullName!, entry.Message);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain("db secret detail", entry.Message);
        Assert.DoesNotContain(Reason, entry.Message);
        Assert.DoesNotContain("ord-1001", entry.Message);
    }

    [Fact]
    public async Task IssueRefund_Cancelled_Throws()
    {
        var (tools, reader, logger) = Create();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.IssueRefundAsync("ord-1001", Reason, cancellation.Token));
        Assert.Empty(reader.Calls);
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("backend_error"));
    }

    [Fact]
    public async Task IssueRefund_ReaderThrowsCancellation_IsNotConvertedToAnErrorResult()
    {
        var (tools, reader, _) = Create();
        reader.ThrowOnCall = new OperationCanceledException();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.IssueRefundAsync("ord-1001", Reason, Ct));
    }

    [Fact]
    public void IssueRefund_TakesOnlyOrderIdAndReason()
    {
        var method = typeof(MarketplaceWriteTools).GetMethod(nameof(MarketplaceWriteTools.IssueRefundAsync))!;

        Assert.Equal(
            ["orderId", "reason", "cancellationToken"],
            method.GetParameters().Select(parameter => parameter.Name));
    }

    [Fact]
    public async Task IssueRefund_LedgerThrows_ReturnsFixedErrorAndNoProposal()
    {
        var ledger = new FakeRefundLedger { ThrowOnCall = new InvalidOperationException("ledger secret detail") };
        var (tools, _, logger) = Create(inner: ledger.Marketplace());

        var result = await tools.IssueRefundAsync("ord-1001", Reason, Ct);

        AssertError(result, MarketplaceWriteTools.BackendErrorMessage);
        Assert.DoesNotContain("ledger secret detail", ToolResultText.Of(result));
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("backend_error", entry.Message);
        Assert.DoesNotContain("ledger secret detail", entry.Message);
    }

    [Fact]
    public async Task IssueRefund_LedgerCancelled_Throws()
    {
        var ledger = new FakeRefundLedger { WaitUntilCancelled = true };
        var (tools, _, _) = Create(inner: ledger.Marketplace());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = tools.IssueRefundAsync("ord-1001", Reason, cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task IssueRefund_PartlyRefundedInTheLedger_ProposesTheLiveRemainder()
    {
        var ledger = new FakeRefundLedger().Set("acme", "pay-1001", 200.00m);
        var (tools, _, _) = Create(inner: ledger.Marketplace());

        var json = Json(await tools.IssueRefundAsync("ord-1001", Reason, Ct));

        Assert.Equal(250.00m, json.GetProperty("amount").GetDecimal());
        Assert.Equal(["pay-1001"], json.GetProperty("paymentIds").EnumerateArray().Select(id => id.GetString()));
    }

    [Fact]
    public async Task IssueRefund_FullyRefundedInTheLedger_IsNotRefundable()
    {
        var ledger = new FakeRefundLedger().Set("acme", "pay-1001", 450.00m);
        var (tools, _, _) = Create(inner: ledger.Marketplace());

        AssertError(await tools.IssueRefundAsync("ord-1001", Reason, Ct), MarketplaceWriteTools.NotRefundableMessage);
    }
}
