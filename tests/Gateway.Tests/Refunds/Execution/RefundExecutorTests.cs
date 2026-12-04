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

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T10:15:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // acme ord-1001 in the embedded seed: usr-1001 is the client, pay-1001 is OnHold, 450.00 USD.
    private static ApprovedRefund Refund(
        string tenantId = "acme",
        string orderId = "ord-1001",
        string requesterId = "usr-1001",
        string[]? paymentIds = null,
        decimal amount = 450.00m,
        string currency = "USD") =>
        new(Guid.CreateVersion7(), tenantId, Guid.CreateVersion7(), requesterId, orderId, paymentIds ?? ["pay-1001"], amount, currency);

    [Fact]
    public async Task Execute_Refunded_RecordsExecutedAndTicketAnswer()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", Replayed: false));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Executed), result);
        var call = Assert.Single(writer.Calls);
        Assert.Equal(
            ("acme", refund.Id.ToString("N"), "ord-1001", "usr-1001", "450.00", "USD"),
            (call.TenantId, call.IdempotencyKey, call.OrderId, call.RequesterId, call.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture), call.Currency));
        Assert.Equal(["pay-1001"], call.PaymentIds);

        var (id, record) = Assert.Single(store.Records);
        Assert.Equal(refund.Id, id);
        Assert.Equal(
            new RefundExecutionRecord(RefundRequestStatus.Executed, null, Now, "Your refund of 450.00 USD for order ord-1001 has been issued."),
            record);
        Assert.Equal(("Your refund of 450.00 USD for order ord-1001 has been issued.", Now), store.TicketAnswers[refund.TicketId]);
        Assert.Equal(RefundRequestStatus.Executed, store.StatusOf(refund.Id));
        Assert.Contains($"Refund request {refund.Id} for tenant acme: executed, now Executed", logs.AllText);
        Assert.DoesNotContain("450.00", logs.AllText);
    }

    [Fact]
    public void Execute_Refunded_AnswerUsesInvariantTwoDecimals()
    {
        Assert.Equal("Your refund of 1200.50 GBP for order ord-1 has been issued.", RefundExecutor.ExecutedAnswer(1200.5m, "GBP", "ord-1"));
        Assert.Equal("Your refund of 7.00 EUR for order ord-2 has been issued.", RefundExecutor.ExecutedAnswer(7m, "EUR", "ord-2"));

        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("Your refund of 1200.50 GBP for order ord-1 has been issued.", RefundExecutor.ExecutedAnswer(1200.5m, "GBP", "ord-1"));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(PaymentRefundRefusal.InvalidRequest, "invalid_request")]
    [InlineData(PaymentRefundRefusal.OrderNotFound, "order_not_found")]
    [InlineData(PaymentRefundRefusal.NotClient, "not_client")]
    [InlineData(PaymentRefundRefusal.OrderNotRefundable, "order_not_refundable")]
    [InlineData(PaymentRefundRefusal.PaymentNotRefundable, "payment_not_refundable")]
    [InlineData(PaymentRefundRefusal.AmountMismatch, "amount_mismatch")]
    [InlineData(PaymentRefundRefusal.CurrencyMismatch, "currency_mismatch")]
    [InlineData(PaymentRefundRefusal.IdempotencyConflict, "idempotency_conflict")]
    public async Task Execute_Refused_RecordsFailedWithCode(PaymentRefundRefusal reason, string code)
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refused(reason));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Failed), result);
        Assert.Single(writer.Calls);
        var (_, record) = Assert.Single(store.Records);
        Assert.Equal(
            new RefundExecutionRecord(
                RefundRequestStatus.Failed, code, Now,
                "Your refund for order ord-1001 could not be issued. A human support agent will follow up."),
            record);
        Assert.Equal(record.TicketAnswer, store.TicketAnswers[refund.TicketId].Answer);
        Assert.Contains($"now Failed (failure code {code})", logs.AllText);
    }

    [Fact]
    public void FailureCodes_CoverEveryRefusal()
    {
        Assert.Equal(Enum.GetValues<PaymentRefundRefusal>().Length, RefundFailureCodes.All.Distinct().Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundFailureCodes.For((PaymentRefundRefusal)99));
    }

    [Fact]
    public async Task Execute_StaleSnapshot_RecordsFailedWithoutRefunding()
    {
        // The payment was refunded through another key after the proposal: the live re-check refuses it.
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        await marketplace.RefundPaymentsAsync(new PaymentRefund("acme", "other", "ord-1001", "usr-1001", ["pay-1001"], 450.00m, "USD"), Ct);
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);

        var result = await Executor(store, marketplace).ExecuteAsync(refund.Id, "acme", Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Failed), result);
        Assert.Equal("payment_not_refundable", Assert.Single(store.Records).Record.FailureCode);
    }

    [Fact]
    public async Task Execute_RealMarketplace_RefundsThePayment()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);

        var result = await Executor(store, marketplace).ExecuteAsync(refund.Id, "acme", Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Executed), result);
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public async Task Execute_WriterThrows_LeavesApproved()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => throw new InvalidOperationException(SecretDetail));
        var logs = new CapturingLoggerProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", Ct));

        Assert.Single(writer.Calls);
        Assert.Empty(store.Records);
        Assert.Empty(store.TicketAnswers);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
        Assert.Contains($"Refund request {refund.Id} for tenant acme: not executed (System.InvalidOperationException)", logs.AllText);
        AssertNoSensitiveLogs(logs);
    }

    [Fact]
    public async Task Execute_WriterTimesOut_LeavesApproved()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        var writer = new FakeRefundWriter(_ => null, waitUntilCancelled: true);
        var logs = new CapturingLoggerProvider();
        var executor = Executor(store, writer, logs, requestTimeout: TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<TimeoutException>(() => executor.ExecuteAsync(refund.Id, "acme", Ct));

        Assert.True(writer.ObservedCancellation);
        Assert.Empty(store.Records);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor(store, writer).ExecuteAsync(refund.Id, "acme", stopping.Token));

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
        var executor = Executor(store, writer, logs);

        // The backend refunds, then the commit fails: nothing is recorded and the request stays Approved.
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(refund.Id, "acme", Ct));
        Assert.Empty(store.Records);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(refund.Id));
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
        Assert.DoesNotContain(FakeRefundExecutionStore.CommitFailureDetail, logs.AllText);

        // The retry replays the backend's result through the same key and records Executed.
        var result = await executor.ExecuteAsync(refund.Id, "acme", Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Executed), result);
        Assert.Equal(
            [false, true],
            writer.Results.Select(outcome => Assert.IsType<PaymentRefundResult.Refunded>(outcome).Replayed));
        Assert.Equal(RefundRequestStatus.Executed, Assert.Single(store.Records).Record.Status);
        Assert.Equal("Your refund of 450.00 USD for order ord-1001 has been issued.", store.TicketAnswers[refund.TicketId].Answer);
    }

    [Theory]
    [InlineData(RefundRequestStatus.Pending)]
    [InlineData(RefundRequestStatus.Rejected)]
    [InlineData(RefundRequestStatus.Executed)]
    [InlineData(RefundRequestStatus.Failed)]
    public async Task Execute_NotApproved_DoesNotCallWriter(RefundRequestStatus status)
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund, status);
        var writer = new FakeRefundWriter(_ => throw new InvalidOperationException("must not be called"));
        var logs = new CapturingLoggerProvider();

        var result = await Executor(store, writer, logs).ExecuteAsync(refund.Id, "acme", Ct);

        Assert.Equal(new RefundExecutionStoreResult.NotApproved(status), result);
        Assert.Empty(writer.Calls);
        Assert.Empty(store.Records);
        Assert.Equal(status, store.StatusOf(refund.Id));
        Assert.Contains($"it is {status} (not_approved)", logs.AllText);
    }

    [Fact]
    public async Task Execute_Skipped_DoesNotCallWriter()
    {
        var locked = Refund();
        var otherTenant = Refund(tenantId: "globex");
        var store = new FakeRefundExecutionStore().Add(locked).Add(otherTenant).Lock(locked.Id);
        var writer = new FakeRefundWriter(_ => throw new InvalidOperationException("must not be called"));
        var executor = Executor(store, writer);

        // Locked by another executor, another tenant's id, and an unknown id.
        Assert.Equal(new RefundExecutionStoreResult.Skipped(), await executor.ExecuteAsync(locked.Id, "acme", Ct));
        Assert.Equal(new RefundExecutionStoreResult.Skipped(), await executor.ExecuteAsync(otherTenant.Id, "acme", Ct));
        Assert.Equal(new RefundExecutionStoreResult.Skipped(), await executor.ExecuteAsync(Guid.CreateVersion7(), "acme", Ct));

        Assert.Empty(writer.Calls);
        Assert.Empty(store.Records);
        Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(otherTenant.Id));
    }

    [Fact]
    public async Task Execute_Concurrent_CallsWriterOnce()
    {
        var refund = Refund();
        var store = new FakeRefundExecutionStore().Add(refund);
        using var release = new SemaphoreSlim(0);
        var writer = new FakeRefundWriter(_ => new PaymentRefundResult.Refunded(["pay-1001"], 450.00m, "USD", false), gate: release);
        var executor = Executor(store, writer);

        var first = executor.ExecuteAsync(refund.Id, "acme", Ct);
        await writer.Entered.WaitAsync(Ct);
        var second = await executor.ExecuteAsync(refund.Id, "acme", Ct);
        release.Release();

        Assert.Equal(new RefundExecutionStoreResult.Skipped(), second);
        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Executed), await first);
        Assert.Single(writer.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Execute_BlankTenant_Throws(string? tenantId)
    {
        var store = new FakeRefundExecutionStore();

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            Executor(store, new FakeRefundWriter(_ => null)).ExecuteAsync(Guid.CreateVersion7(), tenantId!, Ct));
        Assert.Empty(store.ExecuteCalls);
    }

    [Theory]
    [InlineData(RefundRequestStatus.Executed, "payment_not_refundable")]
    [InlineData(RefundRequestStatus.Failed, null)]
    [InlineData(RefundRequestStatus.Failed, "something_else")]
    [InlineData(RefundRequestStatus.Approved, null)]
    [InlineData(RefundRequestStatus.Pending, null)]
    public void Record_Invalid_Throws(RefundRequestStatus status, string? failureCode)
    {
        var record = new RefundExecutionRecord(status, failureCode, Now, "answer");

        Assert.Throws<ArgumentException>(record.Validate);
    }

    [Fact]
    public void Record_BlankAnswer_Throws()
    {
        Assert.Throws<ArgumentException>(new RefundExecutionRecord(RefundRequestStatus.Executed, null, Now, " ").Validate);
    }

    private static void AssertNoSensitiveLogs(CapturingLoggerProvider logs)
    {
        Assert.DoesNotContain(SecretDetail, logs.AllText);
        Assert.DoesNotContain("450.00", logs.AllText);
        Assert.DoesNotContain("Exception:", logs.AllText);
    }

    private static RefundExecutor Executor(
        IRefundExecutionStore store,
        IMarketplaceRefundWriter writer,
        CapturingLoggerProvider? logs = null,
        TimeSpan? requestTimeout = null)
    {
        var options = new RefundOptions();
        options.Execution.RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
        var loggerFactory = LoggerFactory.Create(builder =>
        {
            if (logs is not null)
            {
                builder.AddProvider(logs);
            }
        });
        return new RefundExecutor(
            store, writer, new FakeTimeProvider(Now), Options.Create(options), loggerFactory.CreateLogger<RefundExecutor>());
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

/// <summary>A clock fixed at one instant; timers are the system's.</summary>
internal sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
