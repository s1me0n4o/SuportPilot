using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using SupportPilot.Marketplace;
using SupportPilot.McpServer.Context;
using SupportPilot.McpServer.Tools;

namespace SupportPilot.McpServer.Tests.Tools;

public class MarketplaceReadToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (MarketplaceReadTools Tools, FakeMarketplaceReader Reader, CapturingLogger<MarketplaceReadTools> Logger) Create(
        string tenantId = "acme", string requesterId = "usr-1001", IMarketplaceReader? inner = null)
    {
        var reader = new FakeMarketplaceReader(inner);
        var logger = new CapturingLogger<MarketplaceReadTools>();
        return (new MarketplaceReadTools(reader, new TicketContext(tenantId, requesterId), logger), reader, logger);
    }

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
    public async Task GetOrder_RequesterIsClient_ReturnsOrderWithPayments()
    {
        var (tools, _, logger) = Create();

        var result = await tools.GetOrderAsync("ord-1001", Ct);

        var text = ToolResultText.Of(result);
        var json = Json(result);
        Assert.Equal("ord-1001", json.GetProperty("id").GetString());
        Assert.Equal("Logo redesign", json.GetProperty("title").GetString());
        Assert.Equal("usr-1001", json.GetProperty("clientId").GetString());
        Assert.Equal("usr-2001", json.GetProperty("freelancerId").GetString());
        Assert.Equal("Delivered", json.GetProperty("status").GetString());
        Assert.Equal(450.00m, json.GetProperty("amount").GetDecimal());
        Assert.Equal("USD", json.GetProperty("currency").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-11-02T10:00:00Z"), json.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(DateTimeOffset.Parse("2026-11-16T17:00:00Z"), json.GetProperty("dueAt").GetDateTimeOffset());
        Assert.Equal(DateTimeOffset.Parse("2026-11-14T15:20:00Z"), json.GetProperty("deliveredAt").GetDateTimeOffset());

        var payment = Assert.Single(json.GetProperty("payments").EnumerateArray());
        Assert.Equal("pay-1001", payment.GetProperty("id").GetString());
        Assert.Equal("OnHold", payment.GetProperty("status").GetString());

        Assert.DoesNotContain("tenant", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("get_order") && entry.Message.Contains("found")
            && entry.Message.Contains("acme"));
    }

    [Fact]
    public async Task GetOrder_RequesterIsFreelancer_ReturnsOrder()
    {
        var (tools, _, _) = Create(requesterId: "usr-2001");

        var json = Json(await tools.GetOrderAsync("ord-1001", Ct));

        Assert.Equal("ord-1001", json.GetProperty("id").GetString());
        Assert.Equal("Logo redesign", json.GetProperty("title").GetString());
    }

    [Fact]
    public async Task GetOrder_RequesterNotAParty_ReturnsNotFound()
    {
        var (tools, reader, logger) = Create();

        var result = await tools.GetOrderAsync("ord-1003", Ct);

        AssertError(result, MarketplaceReadTools.OrderNotFoundMessage);
        Assert.DoesNotContain(nameof(reader.GetOrderPaymentsAsync), reader.Calls);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("not_found"));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("Mobile app icon set"));
    }

    [Theory]
    [InlineData("ord-1003")] // acme order between usr-1002 and usr-2001
    [InlineData("ord-1006")] // exists only in globex
    [InlineData("ord-9999")] // unknown
    public async Task GetOrder_OtherTenantAndUnknownAndNotParty_AreIndistinguishable(string orderId)
    {
        var (tools, _, _) = Create();
        var reference = await tools.GetOrderAsync("ord-1003", Ct);

        var result = await tools.GetOrderAsync(orderId, Ct);

        Assert.Equal(reference.IsError, result.IsError);
        Assert.Equal(ToolResultText.Of(reference), ToolResultText.Of(result));
        AssertError(result, "Order not found.");
        Assert.DoesNotContain(orderId, ToolResultText.Of(result));
    }

    [Fact]
    public async Task GetPayment_OnHold_ReturnsHoldReasonAndExpectedRelease()
    {
        var (tools, _, _) = Create();

        var result = await tools.GetPaymentAsync("pay-1001", Ct);

        var json = Json(result);
        Assert.Equal("pay-1001", json.GetProperty("id").GetString());
        Assert.Equal("ord-1001", json.GetProperty("orderId").GetString());
        Assert.Equal("OnHold", json.GetProperty("status").GetString());
        Assert.Contains("7-day client review window", json.GetProperty("holdReason").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-11-21T15:20:00Z"), json.GetProperty("expectedReleaseAt").GetDateTimeOffset());
        Assert.Equal(450.00m, json.GetProperty("amount").GetDecimal());
        Assert.Equal("USD", json.GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("releasedAt").ValueKind);
        Assert.DoesNotContain("tenant", ToolResultText.Of(result), StringComparison.OrdinalIgnoreCase);
    }

    private const string StubClient = "usr-client";
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-01T10:00:00Z");

    private static Order StubOrder() =>
        new("ord-stub", "acme", StubClient, "usr-freelancer", "Stub order", 900m, "USD", OrderStatus.InProgress, T0,
            T0.AddDays(14), null);

    private static Payment StubPayment(string id, decimal amount, PaymentStatus status, int minutes, decimal refundedAmount) =>
        new(id, "acme", "ord-stub", amount, "USD", status, T0.AddMinutes(minutes),
            status == PaymentStatus.OnHold ? "Held." : null,
            status == PaymentStatus.OnHold ? T0.AddDays(7) : null,
            status == PaymentStatus.Released ? T0.AddDays(10) : null,
            refundedAmount);

    [Fact]
    public async Task GetPayment_ReturnsRefundedAmount()
    {
        // A partly refunded payment (the seed has none) shows how much of it was refunded.
        var stub = new StubMarketplaceReader(
            "acme", [StubOrder()], [StubPayment("pay-partial", 450.00m, PaymentStatus.OnHold, 10, 200.00m)]);
        var (stubTools, _, _) = Create(requesterId: StubClient, inner: stub);

        var partial = await stubTools.GetPaymentAsync("pay-partial", Ct);

        var json = Json(partial);
        Assert.Equal(450.00m, json.GetProperty("amount").GetDecimal());
        Assert.Equal(200.00m, json.GetProperty("refundedAmount").GetDecimal());
        Assert.Contains("\"refundedAmount\":200.00", ToolResultText.Of(partial));

        // On the seed: acme pay-1001 is unrefunded, and pay-1005 (Refunded) shows its full amount.
        var (tools, _, _) = Create();
        Assert.Equal(0m, Json(await tools.GetPaymentAsync("pay-1001", Ct)).GetProperty("refundedAmount").GetDecimal());
        var refunded = Json(await tools.GetPaymentAsync("pay-1005", Ct));
        Assert.Equal("Refunded", refunded.GetProperty("status").GetString());
        Assert.Equal(150.00m, refunded.GetProperty("refundedAmount").GetDecimal());
        Assert.Equal(refunded.GetProperty("amount").GetDecimal(), refunded.GetProperty("refundedAmount").GetDecimal());
    }

    [Fact]
    public async Task GetOrder_PaymentsShowRefundedAmount()
    {
        var stub = new StubMarketplaceReader(
            "acme",
            [StubOrder()],
            [
                StubPayment("pay-new", 200.00m, PaymentStatus.Pending, 30, 0m),
                StubPayment("pay-old", 300.00m, PaymentStatus.OnHold, 10, 100.00m),
                StubPayment("pay-done", 400.00m, PaymentStatus.Refunded, 20, 400.00m),
            ]);
        var (tools, _, _) = Create(requesterId: StubClient, inner: stub);

        var json = Json(await tools.GetOrderAsync("ord-stub", Ct));

        var payments = json.GetProperty("payments").EnumerateArray().ToArray();
        Assert.All(payments, payment => Assert.Equal(
            ["id", "status", "refundedAmount"], payment.EnumerateObject().Select(property => property.Name)));
        Assert.Equal(["pay-old", "pay-done", "pay-new"], payments.Select(payment => payment.GetProperty("id").GetString()));
        Assert.Equal(["OnHold", "Refunded", "Pending"], payments.Select(payment => payment.GetProperty("status").GetString()));
        Assert.Equal([100.00m, 400.00m, 0m], payments.Select(payment => payment.GetProperty("refundedAmount").GetDecimal()));
    }

    [Fact]
    public async Task GetOrder_SeedPaymentShowsZeroRefundedAmount()
    {
        var (tools, _, _) = Create();

        var json = Json(await tools.GetOrderAsync("ord-1001", Ct));

        var payment = Assert.Single(json.GetProperty("payments").EnumerateArray());
        Assert.Equal(0m, payment.GetProperty("refundedAmount").GetDecimal());
    }

    [Theory]
    [InlineData(nameof(MarketplaceReadTools.GetOrderAsync), "ids, statuses and refunded amounts of its payments")]
    [InlineData(nameof(MarketplaceReadTools.GetPaymentAsync), "amount, refunded amount, currency, status and dates")]
    public void ReadTools_DescriptionsMentionTheRefundedAmount(string method, string expected)
    {
        var description = typeof(MarketplaceReadTools).GetMethod(method)!.GetCustomAttribute<DescriptionAttribute>()!;

        Assert.Contains(expected, description.Description);
    }

    [Fact]
    public async Task GetPayment_RequesterIsFreelancer_ReturnsPayment()
    {
        var (tools, _, _) = Create(requesterId: "usr-2001");

        var json = Json(await tools.GetPaymentAsync("pay-1003", Ct));

        Assert.Equal("pay-1003", json.GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("pay-1003")] // acme payment on ord-1003, which usr-1001 is not a party to
    [InlineData("pay-1006")] // exists only in globex
    [InlineData("pay-9999")] // unknown
    public async Task GetPayment_NotPartyOtherTenantUnknown_AreIndistinguishable(string paymentId)
    {
        var (tools, _, _) = Create();
        var reference = await tools.GetPaymentAsync("pay-1003", Ct);

        var result = await tools.GetPaymentAsync(paymentId, Ct);

        Assert.Equal(reference.IsError, result.IsError);
        Assert.Equal(ToolResultText.Of(reference), ToolResultText.Of(result));
        AssertError(result, "Payment not found.");
        Assert.DoesNotContain(paymentId, ToolResultText.Of(result));
    }

    [Fact]
    public async Task GetUserHistory_ReturnsOnlyRequestersOwnTenantRecords()
    {
        var (tools, reader, _) = Create();

        var result = await tools.GetUserHistoryAsync(Ct);

        var text = ToolResultText.Of(result);
        var json = Json(result);
        var user = json.GetProperty("user");
        Assert.Equal("usr-1001", user.GetProperty("id").GetString());
        Assert.Equal("Ada Fernwood", user.GetProperty("displayName").GetString());
        Assert.Equal("Client", user.GetProperty("role").GetString());
        Assert.Equal("IE", user.GetProperty("country").GetString());

        var orderIds = json.GetProperty("orders").EnumerateArray().Select(order => order.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(["ord-1001", "ord-1002", "ord-1005"], orderIds);
        Assert.All(json.GetProperty("orders").EnumerateArray(), order => Assert.False(order.TryGetProperty("payments", out _)));

        var dispute = Assert.Single(json.GetProperty("disputes").EnumerateArray());
        Assert.Equal("dsp-1002", dispute.GetProperty("id").GetString());
        Assert.Equal("ord-1005", dispute.GetProperty("orderId").GetString());
        Assert.Equal("Resolved", dispute.GetProperty("status").GetString());

        // Globex records with overlapping ids must not leak in.
        Assert.DoesNotContain("Rhea Calderbrook", text);
        Assert.DoesNotContain("Data pipeline audit", text);
        Assert.DoesNotContain("Translation from English to German", text);
        Assert.DoesNotContain("Dashboard mockups", text);
        Assert.DoesNotContain("tenant", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([nameof(reader.GetUserHistoryAsync)], reader.Calls);
    }

    [Fact]
    public async Task GetUserHistory_UnknownRequester_ReturnsNotFound()
    {
        var (tools, _, _) = Create(requesterId: "usr-9999");

        var result = await tools.GetUserHistoryAsync(Ct);

        AssertError(result, "No marketplace account was found for this requester.");
    }

    public static TheoryData<string?> InvalidIds() => new()
    {
        null!,
        "",
        "   ",
        new string('a', 101),
        "ord-1001\n",
        "../ord",
        "ord 1001",
    };

    [Theory]
    [MemberData(nameof(InvalidIds))]
    public async Task GetOrder_InvalidId_ReturnsInvalidWithoutCallingReader(string? orderId)
    {
        var (tools, reader, logger) = Create();

        var result = await tools.GetOrderAsync(orderId!, Ct);

        AssertError(result, "The orderId is not valid.");
        if (!string.IsNullOrWhiteSpace(orderId))
        {
            Assert.DoesNotContain(orderId, ToolResultText.Of(result));
        }
        Assert.Empty(reader.Calls);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("invalid_argument"));
    }

    [Theory]
    [MemberData(nameof(InvalidIds))]
    public async Task GetPayment_InvalidId_ReturnsInvalidWithoutCallingReader(string? paymentId)
    {
        var (tools, reader, _) = Create();

        var result = await tools.GetPaymentAsync(paymentId!, Ct);

        AssertError(result, "The paymentId is not valid.");
        if (!string.IsNullOrWhiteSpace(paymentId))
        {
            Assert.DoesNotContain(paymentId, ToolResultText.Of(result));
        }
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task Ids_AtTheMaximumLength_AreAccepted()
    {
        var (tools, reader, _) = Create();

        var result = await tools.GetOrderAsync(new string('a', 100), Ct);

        AssertError(result, "Order not found.");
        Assert.NotEmpty(reader.Calls);
    }

    private static Task<CallToolResult> Call(MarketplaceReadTools tools, string tool, CancellationToken cancellationToken) => tool switch
    {
        MarketplaceReadTools.GetOrderName => tools.GetOrderAsync("ord-1001", cancellationToken),
        MarketplaceReadTools.GetPaymentName => tools.GetPaymentAsync("pay-1001", cancellationToken),
        MarketplaceReadTools.GetUserHistoryName => tools.GetUserHistoryAsync(cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(tool)),
    };

    [Theory]
    [InlineData("get_order")]
    [InlineData("get_payment")]
    [InlineData("get_user_history")]
    public async Task Tools_ReaderThrows_ReturnsBackendErrorWithoutDetails(string tool)
    {
        var (tools, reader, logger) = Create();
        reader.ThrowOnCall = new InvalidOperationException("db secret detail");

        var result = await Call(tools, tool, Ct);

        AssertError(result, "The marketplace backend is unavailable. Try again later or escalate.");
        var text = ToolResultText.Of(result);
        Assert.DoesNotContain("db secret detail", text);
        Assert.DoesNotContain(" at ", text);
        Assert.DoesNotContain(nameof(InvalidOperationException), text);

        var entry = Assert.Single(logger.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Contains(tool, entry.Message);
        Assert.Contains("backend_error", entry.Message);
        Assert.Contains(nameof(InvalidOperationException), entry.Message);
        Assert.DoesNotContain("db secret detail", entry.Message);
    }

    [Theory]
    [InlineData("get_order")]
    [InlineData("get_payment")]
    [InlineData("get_user_history")]
    public async Task Tools_CancelledToken_Throws(string tool)
    {
        var (tools, _, logger) = Create();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(tools, tool, cancellation.Token));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("backend_error"));
    }

    [Theory]
    [InlineData("get_order")]
    [InlineData("get_payment")]
    [InlineData("get_user_history")]
    public async Task Tools_ReaderThrowsCancellation_IsNotConvertedToAnErrorResult(string tool)
    {
        var (tools, reader, _) = Create();
        reader.ThrowOnCall = new OperationCanceledException();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(tools, tool, Ct));
    }

    [Theory]
    [InlineData("get_order")]
    [InlineData("get_payment")]
    [InlineData("get_user_history")]
    public async Task Tools_LedgerThrows_ReturnsBackendErrorAndNeverTheSeedAmounts(string tool)
    {
        var ledger = new FakeRefundLedger { ThrowOnCall = new InvalidOperationException("ledger secret detail") };
        var (tools, _, logger) = Create(inner: ledger.Marketplace());

        var result = await Call(tools, tool, Ct);

        AssertError(result, MarketplaceReadTools.BackendErrorMessage);
        Assert.DoesNotContain("ledger secret detail", ToolResultText.Of(result));
        Assert.Equal(["acme"], ledger.Tenants.Distinct());
        var entry = Assert.Single(logger.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Contains("backend_error", entry.Message);
        Assert.DoesNotContain("ledger secret detail", entry.Message);
    }

    [Theory]
    [InlineData("get_order")]
    [InlineData("get_payment")]
    [InlineData("get_user_history")]
    public async Task Tools_LedgerCancelled_Throws(string tool)
    {
        var ledger = new FakeRefundLedger { WaitUntilCancelled = true };
        var (tools, _, logger) = Create(inner: ledger.Marketplace());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = Call(tools, tool, cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("backend_error"));
    }

    [Fact]
    public async Task GetPayment_PartlyRefundedInTheLedger_ReturnsTheLiveRefundedAmount()
    {
        var ledger = new FakeRefundLedger().Set("acme", "pay-1001", 200.00m).Set("globex", "pay-1002", 950.00m);
        var (tools, _, _) = Create(inner: ledger.Marketplace());

        var json = Json(await tools.GetPaymentAsync("pay-1001", Ct));

        Assert.Equal(200.00m, json.GetProperty("refundedAmount").GetDecimal());
        Assert.Equal("OnHold", json.GetProperty("status").GetString());
    }
}
