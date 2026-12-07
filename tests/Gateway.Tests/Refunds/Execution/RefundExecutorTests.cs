using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Gateway.Refunds.Execution;
using SupportPilot.Gateway.Tests.Tickets;
using SupportPilot.Marketplace;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds.Execution;

public class RefundExecutorTests
{
    private const string SecretDetail = "secret-detail";
    private const string ExecutedText = "Your refund of 450.00 USD for order ord-1001 has been issued.";
    private const string FailedText = "Your refund for order ord-1001 could not be issued. A human support agent will follow up.";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T10:15:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // acme ord-1001 in the embedded seed: usr-1001 is the client, pay-1001 is OnHold, 450.00 USD.
    private static ApprovedRefund Refund(
        string tenantId = "acme",
        string orderId = "ord-1001",
        string requesterId = "usr-1001",
        string[]? paymentIds = null,
        decimal amount = 450.00m,
        string currency = "USD",
        RefundRequestKind kind = RefundRequestKind.Refund,
        decimal? approvedAmount = null) =>
        new(Guid.CreateVersion7(), tenantId, Guid.CreateVersion7(), requesterId, orderId, paymentIds ?? ["pay-1001"], amount, currency, kind,
            approvedAmount ?? amount);

    // acme ord-1008 in the embedded seed: Disputed, usr-1003 is the client, pay-1008 is Released, 250.00 EUR.
    private static ApprovedRefund Clawback() =>
        Refund(orderId: "ord-1008", requesterId: "usr-1003", paymentIds: ["pay-1008"], amount: 250.00m, currency: "EUR", kind: RefundRequestKind.Clawback);

    private static RefundExecutionOutcome Recorded(ApprovedRefund refund, RefundRequestStatus status, int attempt = 1, bool ticketUpdated = true) =>
        new(new RefundClaimResult.Claimed(attempt), new RefundExecutionStoreResult.Recorded(status, refund.TicketId, ticketUpdated));

    [Fact]
    public async Task Execute_Refunded_RecordsExecutedTicketAnswerAndAuditRow()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", Replayed: false));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed), result);
        var call = Assert.Single(writer.Calls);
        Assert.Equal(
            ("acme", refund.Id.ToString("N"), "ord-1001", "usr-1001", "450.00", "USD"),
            (call.TenantId, call.IdempotencyKey, call.OrderId, call.RequesterId, call.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture), call.Currency));
        Assert.Equal(["pay-1001"], call.PaymentIds);

        var (id, record) = Assert.Single(store.Records);
        Assert.Equal(refund.Id, id);
        Assert.Equal(
            new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, Now, ExecutedText),
            record);
        Assert.Equal((ExecutedText, Now), store.TicketAnswers[refund.TicketId]);
        Assert.Equal(RefundRequestStatus.Executed, store.StatusOf(refund.Id));
        Assert.Equal(
            new FakeRefundExecutionStore.ExecutionRow(refund.Id, "acme", 1, Now, RefundRequestStatus.Executed, "refunded", null, 450.00m, "USD"),
            Assert.Single(store.Executions));
        Assert.Contains($"Refund request {refund.Id} for tenant acme: executed, now Executed", logs.AllText);
        LogAssert.DoesNotContainNumber("450.00", logs.AllText);
        Assert.DoesNotContain("Warning:", logs.AllText);
    }

    [Fact]
    public async Task Execute_SendsApprovedAmount()
    {
        // Proposed 450.00, approved 225.00: the backend gets the approved amount, and so does the audit row.
        var refund = Refund(approvedAmount: 225.00m);
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(call => new PaymentRefundResult.Refunded(call.PaymentIds, call.Amount, call.Currency, Replayed: false));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", 3, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed), result);
        var call = Assert.Single(writer.Calls);
        Assert.Equal(
            new PaymentRefund("acme", refund.Id.ToString("N"), "ord-1001", "usr-1001", call.PaymentIds, 225.00m, "USD", 3, PaymentRefundKind.HeldFunds),
            call);
        Assert.Equal(["pay-1001"], call.PaymentIds);
        Assert.Equal(225.00m, Assert.Single(store.Executions).Amount);
        LogAssert.DoesNotContainNumber("225", logs.AllText);
        LogAssert.DoesNotContainNumber("450", logs.AllText);
    }

    [Fact]
    public async Task Execute_PartialAmount_AnswerNamesApprovedAmount()
    {
        var refund = Refund(approvedAmount: 225.00m);
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(call => new PaymentRefundResult.Refunded(call.PaymentIds, call.Amount, call.Currency, Replayed: false));

        await Executor(store, writer).ExecuteAsync(refund.Id, "acme", null, Ct);

        const string Partial = "Your refund of 225.00 USD for order ord-1001 has been issued.";
        Assert.Equal((Partial, Now), store.TicketAnswers[refund.TicketId]);
        Assert.Equal(Partial, Assert.Single(store.Records).Record.TicketAnswer);
    }

    [Theory]
    [InlineData(PaymentRefundRefusal.AmountMismatch, "amount_mismatch")]
    [InlineData(PaymentRefundRefusal.PaymentNotRefundable, "payment_not_refundable")]
    public async Task Execute_PartialAmountRefused_RecordsApprovedAmount(PaymentRefundRefusal reason, string code)
    {
        var refund = Refund(approvedAmount: 225.00m);
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refused(reason));

        await Executor(store, writer).ExecuteAsync(refund.Id, "acme", null, Ct);

        var row = Assert.Single(store.Executions);
        Assert.Equal((RefundRequestStatus.Failed, code, 225.00m), (row.Outcome, row.FailureCode, row.Amount));
        Assert.Equal(225.00m, Assert.Single(writer.Calls).Amount);
    }

    [Fact]
    public async Task Execute_PartialAmount_WriterTimesOut_RecordsNothing()
    {
        var refund = Refund(approvedAmount: 225.00m);
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => null, waitUntilCancelled: true);
        var executor = Executor(store, writer, requestTimeout: TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<TimeoutException>(() => executor.ExecuteAsync(refund.Id, "acme", null, Ct));

        Assert.Equal(225.00m, Assert.Single(writer.Calls).Amount);
        Assert.Empty(store.Records);
        Assert.Empty(store.Executions);
        Assert.Empty(store.TicketAnswers);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
    }

    [Fact]
    public async Task Execute_PartialAmount_RealMarketplace()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var before = await marketplace.GetPaymentAsync("acme", "pay-1001", Ct);
        var refund = Refund(approvedAmount: 225.00m);
        var store = new FakeRefundExecutionStore().Add(refund);

        var result = await Executor(store, marketplace).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed), result);
        // Still OnHold, with half of it refunded; the order stays Delivered.
        Assert.Equal(before! with { RefundedAmount = 225.00m }, await marketplace.GetPaymentAsync("acme", "pay-1001", Ct));
        Assert.Equal(OrderStatus.Delivered, (await marketplace.GetOrderAsync("acme", "ord-1001", Ct))?.Status);
        Assert.Equal(
            "Your refund of 225.00 USD for order ord-1001 has been issued.", store.TicketAnswers[refund.TicketId].Answer);
        Assert.Equal(225.00m, Assert.Single(store.Executions).Amount);
    }

    [Fact]
    public async Task Execute_Replayed_RecordsReplayedBackendResult()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", Replayed: true));

        var result = await Executor(store, writer).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed), result);
        Assert.Equal(RefundBackendResult.Replayed, Assert.Single(store.Records).Record.BackendResult);
        var row = Assert.Single(store.Executions);
        Assert.Equal((RefundRequestStatus.Executed, "replayed", (string?)null), (row.Outcome, row.BackendResult, row.FailureCode));
        Assert.Equal(ExecutedText, store.TicketAnswers[refund.TicketId].Answer);
    }

    [Fact]
    public void Execute_Refunded_AnswerUsesInvariantTwoDecimals()
    {
        Assert.Equal("Your refund of 1200.50 GBP for order ord-1 has been issued.", RefundExecutor.ExecutedAnswer(1200.5m, "GBP", "ord-1"));
        Assert.Equal("Your refund of 7.00 EUR for order ord-2 has been issued.", RefundExecutionAnswers.Executed(7m, "EUR", "ord-2"));

        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("Your refund of 1200.50 GBP for order ord-1 has been issued.", RefundExecutionAnswers.Executed(1200.5m, "GBP", "ord-1"));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Answers_GenericAndDeadLetteredNameNoOrderOrAmount()
    {
        Assert.Equal("Your refund could not be issued. A human support agent will follow up.", RefundExecutionAnswers.GenericFailed);
        Assert.Equal(
            "We could not confirm your refund yet. A human support agent will check it and follow up.", RefundExecutionAnswers.DeadLettered);
        Assert.Equal(FailedText, RefundExecutor.FailedAnswer("ord-1001"));
        Assert.Equal(FailedText, RefundExecutionAnswers.Failed("ord-1001"));
        foreach (var answer in new[] { RefundExecutionAnswers.GenericFailed, RefundExecutionAnswers.DeadLettered })
        {
            Assert.DoesNotContain("order ", answer);
            Assert.DoesNotContain("ord-", answer);
            Assert.DoesNotMatch(@"\d", answer);
        }
    }

    [Theory]
    [InlineData(PaymentRefundRefusal.InvalidRequest, "invalid_request", true)]
    [InlineData(PaymentRefundRefusal.OrderNotFound, "order_not_found", true)]
    [InlineData(PaymentRefundRefusal.NotClient, "not_client", true)]
    [InlineData(PaymentRefundRefusal.OrderNotRefundable, "order_not_refundable", false)]
    [InlineData(PaymentRefundRefusal.PaymentNotRefundable, "payment_not_refundable", false)]
    [InlineData(PaymentRefundRefusal.AmountMismatch, "amount_mismatch", false)]
    [InlineData(PaymentRefundRefusal.CurrencyMismatch, "currency_mismatch", false)]
    [InlineData(PaymentRefundRefusal.IdempotencyConflict, "idempotency_conflict", false)]
    public async Task Execute_Refused_RecordsFailedWithCodeAndAnswer(PaymentRefundRefusal reason, string code, bool generic)
    {
        // A stored order id the backend does not know is never echoed back to the customer.
        var refund = Refund(orderId: "ord-attacker-chosen");
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refused(reason));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Failed), result);
        Assert.Single(writer.Calls);
        var expectedAnswer = generic
            ? RefundExecutionAnswers.GenericFailed
            : "Your refund for order ord-attacker-chosen could not be issued. A human support agent will follow up.";
        var (_, record) = Assert.Single(store.Records);
        Assert.Equal(new RefundExecutionRecord(RefundRequestStatus.Failed, RefundBackendResult.Refused, code, Now, expectedAnswer), record);
        Assert.Equal(expectedAnswer, store.TicketAnswers[refund.TicketId].Answer);
        Assert.Equal(generic, !store.TicketAnswers[refund.TicketId].Answer.Contains("ord-attacker-chosen", StringComparison.Ordinal));
        Assert.Equal(
            new FakeRefundExecutionStore.ExecutionRow(refund.Id, "acme", 1, Now, RefundRequestStatus.Failed, "refused", code, 450.00m, "USD"),
            Assert.Single(store.Executions));
        Assert.Contains($"now Failed (failure code {code})", logs.AllText);
    }

    [Fact]
    public void FailureCodes_CoverEveryRefusal()
    {
        Assert.Equal(Enum.GetValues<PaymentRefundRefusal>().Length, RefundFailureCodes.All.Distinct().Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundFailureCodes.For((PaymentRefundRefusal)99));
    }

    [Fact]
    public void FailureCodes_FencingIsNotARefusal()
    {
        // A fenced call is not a verdict on the request: no refusal, no failure code, no DB constraint change.
        Assert.Equal(
            [
                "invalid_request", "order_not_found", "not_client", "order_not_refundable",
                "payment_not_refundable", "amount_mismatch", "currency_mismatch", "idempotency_conflict",
            ],
            RefundFailureCodes.All);
        Assert.DoesNotContain(Enum.GetNames<PaymentRefundRefusal>(), name => name.Contains("Fenc", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BackendResultText_IsSnakeCase()
    {
        Assert.Equal(
            ["refunded", "replayed", "refused"],
            Enum.GetValues<RefundBackendResult>().Select(RefundBackendResultText.For));
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundBackendResultText.For((RefundBackendResult)99));
    }

    [Fact]
    public async Task Execute_StaleSnapshot_RecordsFailedWithoutRefunding()
    {
        // The payment was refunded through another key after the proposal: the live re-check refuses it (the full
        // refund also cancelled the order, so the order check refuses first).
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(new PaymentRefund("acme", "other", "ord-1001", "usr-1001", ["pay-1001"], 450.00m, "USD"), Ct);
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);

        var result = await Executor(store, marketplace).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Failed), result);
        Assert.Equal("order_not_refundable", Assert.Single(store.Records).Record.FailureCode);
    }

    [Fact]
    public async Task Execute_RealMarketplace_RefundsThePayment()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);

        var result = await Executor(store, marketplace).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed), result);
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("acme", "ord-1001", Ct))?.Status);
    }

    [Theory]
    [InlineData(RefundRequestKind.Refund, PaymentRefundKind.HeldFunds)]
    [InlineData(RefundRequestKind.Clawback, PaymentRefundKind.Clawback)]
    public async Task Execute_PassesKindToBackend(RefundRequestKind stored, PaymentRefundKind sent)
    {
        var refund = Refund(kind: stored);
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", Replayed: false));

        var result = await Executor(store, writer).ExecuteAsync(refund.Id, "acme", 5, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed), result);
        var call = Assert.Single(writer.Calls);
        Assert.Equal(sent, call.Kind);
        Assert.Equal((refund.Id.ToString("N"), 5L), (call.IdempotencyKey, call.FencingToken));
        // The answer is the same for both kinds.
        Assert.Equal(ExecutedText, store.TicketAnswers[refund.TicketId].Answer);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public async Task Execute_UndefinedKind_NoBackendCall(int kind)
    {
        var refund = Refund(kind: (RefundRequestKind)kind);
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", Replayed: false));
        var logs = new CapturingLoggerProvider();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", null, Ct));

        Assert.Empty(writer.Calls);
        Assert.Empty(store.Records);
        Assert.Empty(store.Executions);
        Assert.Empty(store.TicketAnswers);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
        Assert.Contains($"Refund request {refund.Id} for tenant acme: not executed (System.ArgumentOutOfRangeException)", logs.AllText);
        AssertNoSensitiveLogs(logs);
    }

    [Fact]
    public async Task Execute_Clawback_RealMarketplace_RefundsTheReleasedPayment()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var refund = Clawback();
        var store = new FakeRefundExecutionStore().Add(refund);

        var result = await Executor(store, marketplace).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed), result);
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("acme", "pay-1008", Ct))?.Status);
        Assert.Equal(OrderStatus.Cancelled, (await marketplace.GetOrderAsync("acme", "ord-1008", Ct))?.Status);
        Assert.Equal(
            "Your refund of 250.00 EUR for order ord-1008 has been issued.", store.TicketAnswers[refund.TicketId].Answer);
    }

    [Fact]
    public async Task Execute_ClawbackAsHeldFunds_RealMarketplace_IsRefused()
    {
        // The same released payment stored as a plain refund: the backend never takes released funds without the kind.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var refund = Clawback() with { Kind = RefundRequestKind.Refund };
        var store = new FakeRefundExecutionStore().Add(refund);

        var result = await Executor(store, marketplace).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Failed), result);
        Assert.Equal("payment_not_refundable", Assert.Single(store.Records).Record.FailureCode);
        Assert.Equal(PaymentStatus.Released, (await marketplace.GetPaymentAsync("acme", "pay-1008", Ct))?.Status);
    }

    [Fact]
    public async Task Execute_ClawbackOrderNoLongerDisputed_Failed()
    {
        // Between approval and execution the order stopped being Disputed: here a refund through another key cancelled it.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        Assert.IsType<PaymentRefundResult.Refunded>(await marketplace.RefundPaymentsAsync(
            new PaymentRefund("acme", "other", "ord-1008", "usr-1003", ["pay-1008"], 250.00m, "EUR", Kind: PaymentRefundKind.Clawback), Ct));
        var refund = Clawback();
        var store = new FakeRefundExecutionStore().Add(refund);

        var result = await Executor(store, marketplace).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Failed), result);
        Assert.Equal(
            new RefundExecutionRecord(
                RefundRequestStatus.Failed, RefundBackendResult.Refused, "order_not_refundable", Now,
                "Your refund for order ord-1008 could not be issued. A human support agent will follow up."),
            Assert.Single(store.Records).Record);
        Assert.Equal(
            "Your refund for order ord-1008 could not be issued. A human support agent will follow up.",
            store.TicketAnswers[refund.TicketId].Answer);
        Assert.Equal(RefundRequestStatus.Failed, store.StatusOf(refund.Id));
    }

    [Fact]
    public async Task Execute_ClawbackRefusedByAFakeWriter_RecordsOrderNotRefundable()
    {
        var refund = Clawback();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refused(PaymentRefundRefusal.OrderNotRefundable));

        var result = await Executor(store, writer).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Failed), result);
        Assert.Equal(PaymentRefundKind.Clawback, Assert.Single(writer.Calls).Kind);
        Assert.Equal("order_not_refundable", Assert.Single(store.Records).Record.FailureCode);
        Assert.Equal(RefundExecutionAnswers.Failed("ord-1008"), store.TicketAnswers[refund.TicketId].Answer);
    }

    [Theory]
    [InlineData(42L)]
    [InlineData(null)]
    public async Task ExecuteAsync_SendsTheFencingTokenToTheWriter(long? fencingToken)
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", Replayed: false));

        var result = await Executor(store, writer).ExecuteAsync(refund.Id, "acme", fencingToken, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed), result);
        Assert.Equal(fencingToken, Assert.Single(writer.Calls).FencingToken);
    }

    [Fact]
    public async Task ExecuteAsync_FencedResult_ThrowsAndRecordsNothing()
    {
        // The real sample marketplace has already seen token 7 from a newer lease holder.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        Assert.IsType<PaymentRefundResult.Refused>(await marketplace.RefundPaymentsAsync(
            new PaymentRefund("globex", "newer", "ord-unknown", "usr-1", ["pay-x"], 1m, "USD", FencingToken: 7), Ct));
        var writer = new RecordingWriter(marketplace);
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var logs = new CapturingLoggerProvider();
        var clock = new FakeTimeProvider(Now);
        var executor = Executor(store, writer, logs, clock: clock);

        var fenced = await Assert.ThrowsAsync<RefundFencedException>(() => executor.ExecuteAsync(refund.Id, "acme", 6, Ct));

        Assert.IsType<PaymentRefundResult.Fenced>(Assert.Single(writer.Results));
        Assert.DoesNotContain(refund.Id.ToString(), fenced.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(refund.Id.ToString("N"), fenced.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(store.Records);
        Assert.Empty(store.Executions);
        Assert.Empty(store.TicketAnswers);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
        Assert.Equal((1, Now, Now.AddMinutes(1)), store.AttemptsOf(refund.Id));
        Assert.Equal(PaymentStatus.OnHold, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
        Assert.Contains(
            $"Refund request {refund.Id} for tenant acme: not executed ({typeof(RefundFencedException).FullName})", logs.AllText);
        AssertNoSensitiveLogs(logs);

        // A later call with a current token executes it normally, through the same key.
        clock.Now = Now.AddMinutes(1);
        var result = await executor.ExecuteAsync(refund.Id, "acme", 7, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed, attempt: 2), result);
        Assert.False(Assert.IsType<PaymentRefundResult.Refunded>(writer.Results.Last()).Replayed);
        Assert.Equal(RefundRequestStatus.Executed, store.StatusOf(refund.Id));
        Assert.Equal((2, "refunded"), (Assert.Single(store.Executions).Attempt, Assert.Single(store.Executions).BackendResult));
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public async Task ExecuteAsync_FencedResultFromAFakeWriter_ThrowsAndRecordsNothing()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Fenced());

        await Assert.ThrowsAsync<RefundFencedException>(() => Executor(store, writer).ExecuteAsync(refund.Id, "acme", 3, Ct));

        Assert.Equal(3, Assert.Single(writer.Calls).FencingToken);
        Assert.Empty(store.Records);
        Assert.Empty(store.Executions);
        Assert.Empty(store.TicketAnswers);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
        Assert.Equal(1, store.AttemptsOf(refund.Id).AttemptCount);
    }

    [Fact]
    public async Task Execute_WriterThrows_LeavesApprovedWithAttemptCounted()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => throw new InvalidOperationException(SecretDetail));
        var logs = new CapturingLoggerProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", null, Ct));

        Assert.Single(writer.Calls);
        Assert.Empty(store.Records);
        Assert.Empty(store.Executions);
        Assert.Empty(store.TicketAnswers);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
        // Counted before the backend call, with the default 1-minute backoff.
        Assert.Equal((1, Now, Now.AddMinutes(1)), store.AttemptsOf(refund.Id));
        Assert.Contains($"Refund request {refund.Id} for tenant acme: not executed (System.InvalidOperationException)", logs.AllText);
        AssertNoSensitiveLogs(logs);
    }

    [Fact]
    public async Task Execute_WriterTimesOut_LeavesApprovedWithAttemptCounted()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => null, waitUntilCancelled: true);
        var logs = new CapturingLoggerProvider();
        var executor = Executor(store, writer, logs, requestTimeout: TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<TimeoutException>(() => executor.ExecuteAsync(refund.Id, "acme", null, Ct));

        Assert.True(writer.ObservedCancellation);
        Assert.Empty(store.Records);
        Assert.Empty(store.Executions);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
        Assert.Equal((1, Now, Now.AddMinutes(1)), store.AttemptsOf(refund.Id));
        Assert.Contains($"Refund request {refund.Id} for tenant acme: not executed within 00:00:00.1000000 (timeout)", logs.AllText);
        AssertNoSensitiveLogs(logs);
    }

    [Fact]
    public async Task Execute_CallerCancels_PropagatesCancellation()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => null, waitUntilCancelled: true);
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor(store, writer).ExecuteAsync(refund.Id, "acme", null, stopping.Token));

        Assert.Empty(store.Records);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
    }

    [Fact]
    public async Task Execute_CommitFailsThenRetry_RefundsOnce()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var writer = new RecordingWriter(marketplace);
        var refund = Refund();
        var store = new FakeRefundExecutionStore { FailNextCommit = true }.Add(refund);
        var logs = new CapturingLoggerProvider();
        var clock = new FakeTimeProvider(Now);
        var executor = Executor(store, writer, logs, clock: clock);

        // The backend refunds, then the commit fails: nothing is recorded, no audit row, the attempt still counts.
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(refund.Id, "acme", null, Ct));
        Assert.Empty(store.Records);
        Assert.Empty(store.Executions);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
        Assert.Equal(1, store.AttemptsOf(refund.Id).AttemptCount);
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
        Assert.DoesNotContain(FakeRefundExecutionStore.CommitFailureDetail, logs.AllText);

        // Before its backoff ends, the request is not due and the backend is not called.
        Assert.Equal(new RefundExecutionOutcome(new RefundClaimResult.NotDue()), await executor.ExecuteAsync(refund.Id, "acme", null, Ct));
        Assert.Single(writer.Results);

        // After it, the retry replays the backend's result through the same key and records Executed.
        clock.Now = Now.AddMinutes(1);
        var result = await executor.ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed, attempt: 2), result);
        Assert.Equal(
            [false, true],
            writer.Results.Select(outcome => Assert.IsType<PaymentRefundResult.Refunded>(outcome).Replayed));
        Assert.Equal(RefundRequestStatus.Executed, Assert.Single(store.Records).Record.Status);
        var row = Assert.Single(store.Executions);
        Assert.Equal((2, "replayed"), (row.Attempt, row.BackendResult));
        Assert.Equal(ExecutedText, store.TicketAnswers[refund.TicketId].Answer);
    }

    [Theory]
    [InlineData(RefundRequestStatus.Pending)]
    [InlineData(RefundRequestStatus.Rejected)]
    [InlineData(RefundRequestStatus.Executed)]
    [InlineData(RefundRequestStatus.Failed)]
    [InlineData(RefundRequestStatus.DeadLettered)]
    public async Task Execute_NotApproved_DoesNotCallWriter(RefundRequestStatus status)
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund, status);
        var writer = new FakeRefundWriter(_ => throw new InvalidOperationException("must not be called"));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(new RefundExecutionOutcome(new RefundClaimResult.NotApproved(status)), result);
        Assert.Empty(writer.Calls);
        Assert.Empty(store.Records);
        Assert.Empty(store.Executions);
        Assert.Equal(status, store.StatusOf(refund.Id));
        Assert.Equal(0, store.AttemptsOf(refund.Id).AttemptCount);
        Assert.Contains($"it is {status} (not_approved)", logs.AllText);
    }

    [Fact]
    public async Task Execute_NotDue_DoesNotCallWriterOrCount()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund, attemptCount: 2, lastAttemptAt: Now.AddMinutes(-1), nextAttemptAt: Now.AddTicks(1));
        var writer = new FakeRefundWriter(_ => throw new InvalidOperationException("must not be called"));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(new RefundExecutionOutcome(new RefundClaimResult.NotDue()), result);
        Assert.Empty(writer.Calls);
        Assert.Equal((2, Now.AddMinutes(-1), Now.AddTicks(1)), store.AttemptsOf(refund.Id));
        Assert.Contains("(not_due)", logs.AllText);
    }

    [Fact]
    public async Task Execute_MaxAttemptsReached_DeadLettersWithoutCallingWriter()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund, attemptCount: 5, lastAttemptAt: Now.AddHours(-1), nextAttemptAt: Now);
        var writer = new FakeRefundWriter(_ => throw new InvalidOperationException("must not be called"));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(new RefundExecutionOutcome(new RefundClaimResult.DeadLettered(refund.TicketId, true, 5)), result);
        Assert.Empty(writer.Calls);
        Assert.Equal(RefundRequestStatus.DeadLettered, store.StatusOf(refund.Id));
        Assert.Equal((RefundExecutionAnswers.DeadLettered, Now), store.TicketAnswers[refund.TicketId]);
        Assert.Equal(
            new FakeRefundExecutionStore.ExecutionRow(refund.Id, "acme", 5, Now, RefundRequestStatus.DeadLettered, null, null, 450.00m, "USD"),
            Assert.Single(store.Executions));
        Assert.Contains($"Warning: Refund request {refund.Id} for tenant acme: dead-lettered after 5 attempts", logs.AllText);
        Assert.DoesNotContain(RefundExecutionAnswers.DeadLettered, logs.AllText);
    }

    [Fact]
    public async Task Execute_FailingBackend_DeadLettersAfterMaxAttempts()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => throw new TimeoutException());
        var clock = new FakeTimeProvider(Now);
        var executor = Executor(store, writer, clock: clock, maxAttempts: 2);

        await Assert.ThrowsAsync<TimeoutException>(() => executor.ExecuteAsync(refund.Id, "acme", null, Ct));
        Assert.Equal((1, Now, Now.AddMinutes(1)), store.AttemptsOf(refund.Id));

        clock.Now = Now.AddMinutes(1);
        await Assert.ThrowsAsync<TimeoutException>(() => executor.ExecuteAsync(refund.Id, "acme", null, Ct));
        // The backoff doubles: 2 minutes after the second attempt.
        Assert.Equal((2, Now.AddMinutes(1), Now.AddMinutes(3)), store.AttemptsOf(refund.Id));

        clock.Now = Now.AddMinutes(3);
        var result = await executor.ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(new RefundExecutionOutcome(new RefundClaimResult.DeadLettered(refund.TicketId, true, 2)), result);
        Assert.Equal(2, writer.Calls.Count);
        Assert.Equal(RefundRequestStatus.DeadLettered, store.StatusOf(refund.Id));
        Assert.Equal(2, Assert.Single(store.Executions).Attempt);
        Assert.Empty(store.Records);
    }

    [Fact]
    public async Task Execute_TicketMissing_RecordsOutcomeAndWarns()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        store.MissingTickets[refund.TicketId] = true;
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", Replayed: false));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed, ticketUpdated: false), result);
        Assert.Equal(RefundRequestStatus.Executed, store.StatusOf(refund.Id));
        Assert.Single(store.Executions);
        Assert.Single(logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.Contains(
            $"Warning: Refund request {refund.Id} for tenant acme: the outcome is recorded but ticket {refund.TicketId} was not updated",
            logs.AllText);
        Assert.DoesNotContain(ExecutedText, logs.AllText);
    }

    [Fact]
    public async Task Execute_TicketMissingOnDeadLetter_DeadLettersAndWarns()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund, attemptCount: 5);
        store.MissingTickets[refund.TicketId] = true;
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, new FakeRefundWriter(_ => null), logs).ExecuteAsync(refund.Id, "acme", null, Ct);

        Assert.Equal(new RefundExecutionOutcome(new RefundClaimResult.DeadLettered(refund.TicketId, false, 5)), result);
        Assert.Equal(RefundRequestStatus.DeadLettered, store.StatusOf(refund.Id));
        Assert.Single(store.Executions);
        Assert.Contains(
            $"Warning: Refund request {refund.Id} for tenant acme: the outcome is recorded but ticket {refund.TicketId} was not updated",
            logs.AllText);
        Assert.DoesNotContain(RefundExecutionAnswers.DeadLettered, logs.AllText);
    }

    [Fact]
    public async Task Execute_Skipped_DoesNotCallWriter()
    {
        var locked = Refund();
        var otherTenant = Refund(tenantId: "globex");
        var store = new FakeRefundExecutionStore().Add(locked).Add(otherTenant).Lock(locked.Id);
        var writer = new FakeRefundWriter(_ => throw new InvalidOperationException("must not be called"));
        var executor = Executor(store, writer);
        var skipped = new RefundExecutionOutcome(new RefundClaimResult.Skipped());

        // Locked by another executor, another tenant's id, and an unknown id.
        Assert.Equal(skipped, await executor.ExecuteAsync(locked.Id, "acme", null, Ct));
        Assert.Equal(skipped, await executor.ExecuteAsync(otherTenant.Id, "acme", null, Ct));
        Assert.Equal(skipped, await executor.ExecuteAsync(Guid.CreateVersion7(), "acme", null, Ct));

        Assert.Empty(writer.Calls);
        Assert.Empty(store.Records);
        Assert.Empty(store.ExecuteCalls);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(otherTenant.Id));
        Assert.Equal(0, store.AttemptsOf(otherTenant.Id).AttemptCount);
    }

    [Fact]
    public async Task Store_StaleAttempt_SkipsWithoutCallingBack()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund, attemptCount: 2);
        var called = false;

        var result = await store.ExecuteAsync(refund.Id, "acme", 1, (_, _) =>
        {
            called = true;
            return Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, Now, ExecutedText));
        }, Ct);

        Assert.Equal(new RefundExecutionStoreResult.Skipped(), result);
        Assert.False(called);
        Assert.Empty(store.Executions);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
    }

    [Fact]
    public async Task Execute_Concurrent_CallsWriterOnce()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        using var release = new SemaphoreSlim(0);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", false), gate: release);
        var executor = Executor(store, writer);

        var first = executor.ExecuteAsync(refund.Id, "acme", null, Ct);
        await writer.Entered.WaitAsync(Ct);
        var second = await executor.ExecuteAsync(refund.Id, "acme", null, Ct);
        release.Release();

        Assert.Equal(new RefundExecutionOutcome(new RefundClaimResult.Skipped()), second);
        Assert.Equal(Recorded(refund, RefundRequestStatus.Executed), await first);
        Assert.Single(writer.Calls);
        Assert.Single(store.Executions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Execute_BlankTenant_Throws(string? tenantId)
    {
        var store = new FakeRefundExecutionStore();

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            Executor(store, new FakeRefundWriter(_ => null)).ExecuteAsync(Guid.CreateVersion7(), tenantId!, null, Ct));
        Assert.Empty(store.ClaimCalls);
        Assert.Empty(store.ExecuteCalls);
    }

    [Theory]
    [InlineData(RefundRequestStatus.Executed, RefundBackendResult.Refunded, "payment_not_refundable")]
    [InlineData(RefundRequestStatus.Executed, RefundBackendResult.Refused, null)]
    [InlineData(RefundRequestStatus.Failed, RefundBackendResult.Refused, null)]
    [InlineData(RefundRequestStatus.Failed, RefundBackendResult.Refused, "something_else")]
    [InlineData(RefundRequestStatus.Failed, RefundBackendResult.Refunded, "payment_not_refundable")]
    [InlineData(RefundRequestStatus.Failed, RefundBackendResult.Replayed, "payment_not_refundable")]
    [InlineData(RefundRequestStatus.Approved, RefundBackendResult.Refunded, null)]
    [InlineData(RefundRequestStatus.Pending, RefundBackendResult.Refunded, null)]
    [InlineData(RefundRequestStatus.DeadLettered, RefundBackendResult.Refunded, null)]
    [InlineData(RefundRequestStatus.Executed, (RefundBackendResult)99, null)]
    public void Record_Invalid_Throws(RefundRequestStatus status, RefundBackendResult backendResult, string? failureCode)
    {
        var record = new RefundExecutionRecord(status, backendResult, failureCode, Now, "answer");

        Assert.Throws<ArgumentException>(record.Validate);
    }

    [Theory]
    [InlineData(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null)]
    [InlineData(RefundRequestStatus.Executed, RefundBackendResult.Replayed, null)]
    [InlineData(RefundRequestStatus.Failed, RefundBackendResult.Refused, "payment_not_refundable")]
    public void Record_Valid_DoesNotThrow(RefundRequestStatus status, RefundBackendResult backendResult, string? failureCode)
    {
        new RefundExecutionRecord(status, backendResult, failureCode, Now, "answer").Validate();
    }

    [Fact]
    public void Record_BlankAnswer_Throws()
    {
        Assert.Throws<ArgumentException>(new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, Now, " ").Validate);
    }

    private static void AssertNoSensitiveLogs(CapturingLoggerProvider logs)
    {
        Assert.DoesNotContain(SecretDetail, logs.AllText);
        LogAssert.DoesNotContainNumber("450.00", logs.AllText);
        Assert.DoesNotContain("Exception:", logs.AllText);
    }

    private static RefundExecutor Executor(
        IRefundExecutionStore store,
        IMarketplaceRefundWriter writer,
        CapturingLoggerProvider? logs = null,
        TimeSpan? requestTimeout = null,
        FakeTimeProvider? clock = null,
        int? maxAttempts = null)
    {
        var options = new RefundOptions();
        options.Execution.RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
        options.Execution.RetryPolicy.MaxAttempts = maxAttempts ?? options.Execution.RetryPolicy.MaxAttempts;
        var loggerFactory = LoggerFactory.Create(builder =>
        {
            if (logs is not null)
            {
                builder.AddProvider(logs);
            }
        });
        return new RefundExecutor(
            store, writer, clock ?? new FakeTimeProvider(Now), Options.Create(options), loggerFactory.CreateLogger<RefundExecutor>());
    }

    /// <summary>Records each call, then returns what <c>respond</c> gives, optionally after waiting for a gate or cancellation.</summary>
    private sealed class FakeRefundWriter(
        Func<PaymentRefund, PaymentRefundResult?> respond,
        bool waitUntilCancelled = false,
        SemaphoreSlim? gate = null) : IMarketplaceRefundWriter
    {
        public ConcurrentQueue<PaymentRefund> Calls { get; } = new();

        public SemaphoreSlim Entered { get; } = new(0);

        public bool ObservedCancellation { get; private set; }

        public async Task<PaymentRefundResult> RefundPaymentsAsync(PaymentRefund refund, CancellationToken cancellationToken)
        {
            Calls.Enqueue(refund);
            Entered.Release();
            if (waitUntilCancelled)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    ObservedCancellation = cancellationToken.IsCancellationRequested;
                    throw;
                }
            }

            if (gate is not null)
            {
                await gate.WaitAsync(cancellationToken);
            }

            return respond(refund)!;
        }
    }

    /// <summary>Passes every call to a real writer and keeps its results.</summary>
    private sealed class RecordingWriter(IMarketplaceRefundWriter inner) : IMarketplaceRefundWriter
    {
        public ConcurrentQueue<PaymentRefundResult> Results { get; } = new();

        public async Task<PaymentRefundResult> RefundPaymentsAsync(PaymentRefund refund, CancellationToken cancellationToken)
        {
            var result = await inner.RefundPaymentsAsync(refund, cancellationToken);
            Results.Enqueue(result);
            return result;
        }
    }
}

/// <summary>A clock that stays at <see cref="Now"/> until a test moves it; timers are the system's.</summary>
internal sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
{
    private long _ticks = now.UtcTicks;

    public DateTimeOffset Now
    {
        get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
    }

    public override DateTimeOffset GetUtcNow() => Now;
}
