using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Gateway.Refunds.Execution;
using SupportPilot.Gateway.Tests.Tickets;
using SupportPilot.Marketplace;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds.Execution;

public class RefundExecutionServiceTests : IClassFixture<GatewayAppFactory>
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T10:15:00Z");

    private readonly GatewayAppFactory _factory;

    public RefundExecutionServiceTests(GatewayAppFactory factory)
    {
        _factory = factory;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Poll_ExecutesEachListedRequestWithBatchSize()
    {
        var first = Approved();
        var second = Approved("globex");
        var store = new FakeRefundExecutionStore().Add(first).Add(second);
        var executor = new FakeExecutor();

        await RunUntilAsync(store, executor, () => executor.Calls.Count >= 2, batchSize: 7);

        Assert.Equal([(first.Id, "acme"), (second.Id, "globex")], executor.Calls.Take(2).ToArray());
        Assert.All(store.ListCalls, limit => Assert.Equal(7, limit));
    }

    [Fact]
    public async Task Poll_OneRequestFails_BatchContinues()
    {
        var failing = Approved();
        var timingOut = Approved();
        var next = Approved();
        var store = new FakeRefundExecutionStore().Add(failing).Add(timingOut).Add(next);
        var executor = new FakeExecutor
        {
            Failures =
            {
                [failing.Id] = new InvalidOperationException("secret-detail"),
                [timingOut.Id] = new TimeoutException(),
            },
        };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, executor, () => executor.Calls.Any(call => call.Id == next.Id), logs: logs);

        Assert.Equal([failing.Id, timingOut.Id, next.Id], executor.Calls.Take(3).Select(call => call.Id).ToArray());
        Assert.Contains($"Refund request {failing.Id} for tenant acme failed (System.InvalidOperationException)", logs.AllText);
        Assert.Contains($"Refund request {timingOut.Id} for tenant acme failed (System.TimeoutException)", logs.AllText);
        Assert.DoesNotContain("secret-detail", logs.AllText);
    }

    [Fact]
    public async Task Poll_ListFails_NextPollStillRuns()
    {
        var request = Approved();
        var store = new FakeRefundExecutionStore().Add(request);
        store.ListFailures.Enqueue(new InvalidOperationException("secret-detail"));
        var executor = new FakeExecutor();
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, executor, () => !executor.Calls.IsEmpty, logs: logs);

        Assert.True(store.ListCalls.Count >= 2);
        Assert.Equal(request.Id, executor.Calls.First().Id);
        Assert.Contains("Approved refund requests could not be listed (System.InvalidOperationException)", logs.AllText);
        Assert.DoesNotContain("secret-detail", logs.AllText);
    }

    [Fact]
    public async Task Poll_EmptyList_KeepsPolling()
    {
        var store = new FakeRefundExecutionStore();
        var executor = new FakeExecutor();

        await RunUntilAsync(store, executor, () => store.ListCalls.Count >= 3);

        Assert.Empty(executor.Calls);
    }

    [Fact]
    public async Task Stop_WhileExecuting_CancelsCleanly()
    {
        var store = new FakeRefundExecutionStore().Add(Approved());
        var executor = new FakeExecutor { WaitUntilCancelled = true };
        using var service = Service(store, executor);

        await service.StartAsync(Ct);
        await WaitUntilAsync(() => !executor.Calls.IsEmpty);
        var stopped = service.StopAsync(Ct);

        await stopped.WaitAsync(WaitLimit, Ct);
        Assert.True(executor.ObservedCancellation);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Poll_WithRealExecutor_ExecutesApprovedRequest()
    {
        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        var request = Approved();
        var store = new FakeRefundExecutionStore().Add(request);
        var options = Options(TimeSpan.FromMilliseconds(20), 20);
        var executor = new RefundExecutor(
            store, marketplace, TimeProvider.System, options, LoggerFactory.Create(_ => { }).CreateLogger<RefundExecutor>());

        await RunUntilAsync(store, executor, () => !store.Records.IsEmpty, writer: marketplace);

        Assert.Equal(RefundRequestStatus.Executed, store.StatusOf(request.Id));
        Assert.Equal(PaymentStatus.Refunded, (await marketplace.GetPaymentAsync("acme", "pay-1001", Ct))?.Status);
    }

    [Fact]
    public async Task Poll_FailingRequest_KeepsAttemptAndDoesNotBlockNewerRequest()
    {
        var clock = new FakeTimeProvider(Now);
        var failing = Approved();
        var newer = Approved();
        var store = new FakeRefundExecutionStore().Add(failing).Add(newer);
        var writer = new SharedWriter { FailingKeys = { failing.Id.ToString("N") } };
        var executor = RealExecutor(store, writer, clock);
        var logs = new CapturingLoggerProvider();
        using var service = Service(store, executor, logs: logs, writer: writer, timeProvider: clock);

        await service.StartAsync(Ct);
        try
        {
            // The first poll tries the older request, which times out, and still executes the newer one.
            await WaitUntilAsync(() => store.StatusOf(newer.Id) == RefundRequestStatus.Executed);
            Assert.Equal(RefundRequestStatus.Approved, store.StatusOf(failing.Id));
            Assert.Equal((1, Now, Now.AddMinutes(1)), store.AttemptsOf(failing.Id));

            // Until its backoff ends it is not listed, claimed or sent to the backend again.
            var lists = store.ListCalls.Count;
            await WaitUntilAsync(() => store.ListCalls.Count >= lists + 3);
            Assert.Single(writer.Calls, call => call.IdempotencyKey == failing.Id.ToString("N"));
            Assert.Single(store.ClaimCalls, call => call.Id == failing.Id);

            // Once it is due, the next poll tries it again and counts attempt 2 (wait until that attempt has failed too,
            // so the stop below does not interrupt it).
            clock.Now = Now.AddMinutes(1);
            var failed = $"Refund request {failing.Id} for tenant acme failed (System.TimeoutException)";
            await WaitUntilAsync(() => logs.Lines.Count(line => line.Contains(failed, StringComparison.Ordinal)) >= 2);
            Assert.Equal(2, store.AttemptsOf(failing.Id).AttemptCount);
        }
        finally
        {
            await service.StopAsync(Ct);
        }

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal(2, writer.Calls.Count(call => call.IdempotencyKey == failing.Id.ToString("N")));
        Assert.Single(writer.Calls, call => call.IdempotencyKey == newer.Id.ToString("N"));
        Assert.Contains($"Refund request {failing.Id} for tenant acme failed (System.TimeoutException)", logs.AllText);
    }

    [Fact]
    public async Task FakeStore_ListDue_NeverAttemptedFirstThenLeastRecentlyAttempted()
    {
        var attemptedLater = Approved();
        var neverFirst = Approved();
        var attemptedEarlier = Approved();
        var notDue = Approved();
        var rejected = Approved();
        var neverSecond = Approved();
        var dueExactlyNow = Approved();
        var store = new FakeRefundExecutionStore()
            .Add(attemptedLater, attemptCount: 1, lastAttemptAt: Now.AddMinutes(-2), nextAttemptAt: Now.AddMinutes(-1))
            .Add(neverFirst)
            .Add(attemptedEarlier, attemptCount: 2, lastAttemptAt: Now.AddMinutes(-5), nextAttemptAt: Now.AddSeconds(-1))
            .Add(notDue, attemptCount: 1, lastAttemptAt: Now.AddMinutes(-10), nextAttemptAt: Now.AddTicks(1))
            .Add(rejected, RefundRequestStatus.Rejected)
            .Add(neverSecond)
            .Add(dueExactlyNow, attemptCount: 1, lastAttemptAt: Now.AddMinutes(-1), nextAttemptAt: Now);

        Assert.Equal(
            [neverFirst.Id, neverSecond.Id, attemptedEarlier.Id, attemptedLater.Id, dueExactlyNow.Id],
            (await store.ListDueAsync(Now, 10, Ct)).Select(key => key.Id));
        Assert.Equal([neverFirst.Id, neverSecond.Id], (await store.ListDueAsync(Now, 2, Ct)).Select(key => key.Id));
    }

    [Fact]
    public async Task Poll_ProcessLocalWriter_HoldsLeaseBeforeEveryList()
    {
        var request = Approved();
        var store = new FakeRefundExecutionStore().Add(request);
        var lease = new FakeLease(store);
        var executor = new FakeExecutor();

        await RunUntilAsync(store, executor, () => store.ListCalls.Count >= 3, writer: new ProcessLocalWriter(), lease: lease);

        // The first poll held the lease before it listed anything, and every list came after a hold.
        Assert.Equal(0, lease.Calls.First());
        Assert.True(lease.Calls.Count >= store.ListCalls.Count);
        Assert.Equal(request.Id, executor.Calls.First().Id);
    }

    [Fact]
    public async Task Poll_ProcessLocalWriter_HoldsLeaseBeforeEveryRequest()
    {
        var first = Approved();
        var second = Approved();
        var third = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(second).Add(third);
        var lease = new FakeLease(store) { Events = events };
        // A request that fails is still followed by a lease check before the next one.
        var executor = new FakeExecutor { Events = events, Failures = { [first.Id] = new TimeoutException() } };

        await RunUntilAsync(store, executor, () => events.Count >= 8, writer: new ProcessLocalWriter(), lease: lease);

        Assert.Equal(
            ["lease", "list", "lease", Exec(first), "lease", Exec(second), "lease", Exec(third)],
            events.Take(8).ToArray());
    }

    [Fact]
    public async Task Poll_LeaseLostMidBatch_StopsBeforeTheNextRequest()
    {
        var first = Approved();
        var second = Approved();
        var third = Approved();
        var store = new FakeRefundExecutionStore().Add(first).Add(second).Add(third);
        var lease = new FakeLease(store, 1L, 1L, FakeLease.HeldElsewhere);
        var executor = new FakeExecutor();
        var logs = new CapturingLoggerProvider();
        using var service = Service(store, executor, logs: logs, writer: new ProcessLocalWriter(), lease: lease);

        await service.StartAsync(Ct);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteTask!.WaitAsync(WaitLimit, Ct));
        await service.StopAsync(Ct);

        Assert.Contains("another Gateway instance", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([first.Id], executor.Calls.Select(call => call.Id).ToArray());
        Assert.Equal(3, lease.Calls.Count);
        Assert.Single(store.ListCalls);
        Assert.Contains(
            "Critical: Another Gateway instance executes refunds against its own in-memory marketplace", logs.AllText);
    }

    [Fact]
    public async Task Poll_LeaseCheckThrowsMidBatch_SkipsTheRestAndALaterPollExecutesThem()
    {
        var first = Approved();
        var second = Approved();
        var third = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(second).Add(third);
        var lease = new FakeLease(store, 1L, 1L, new InvalidOperationException("secret-detail")) { Events = events };
        var executor = new FakeExecutor { Events = events };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, executor, () => executor.Calls.Any(call => call.Id == third.Id), logs: logs,
            writer: new ProcessLocalWriter(), lease: lease);

        // The first poll executed only the first request; the next poll started over with the pre-list check.
        Assert.Equal(
            ["lease", "list", "lease", Exec(first), "lease", "lease", "list", "lease", Exec(first), "lease", Exec(second), "lease", Exec(third)],
            events.Take(13).ToArray());
        Assert.Contains("Error: The refund executor lease could not be checked (System.InvalidOperationException)", logs.AllText);
        Assert.DoesNotContain("secret-detail", logs.AllText);
    }

    [Fact]
    public async Task Poll_LeaseCheckTimesOutMidBatch_SkipsTheRestOfThePoll()
    {
        var first = Approved();
        var second = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(second);
        var lease = new FakeLease(store, 1L, 1L, FakeLease.Hang) { Events = events };
        var executor = new FakeExecutor { Events = events };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, executor, () => executor.Calls.Any(call => call.Id == second.Id), logs: logs,
            writer: new ProcessLocalWriter(), lease: lease, requestTimeout: TimeSpan.FromMilliseconds(200));

        Assert.True(lease.HungCallCancelled);
        Assert.Equal(
            ["lease", "list", "lease", Exec(first), "lease", "lease", "list", "lease", Exec(first), "lease", Exec(second)],
            events.Take(11).ToArray());
        Assert.Contains("Error: The refund executor lease could not be checked (System.Threading.Tasks.TaskCanceledException)", logs.AllText);
    }

    [Fact]
    public async Task Poll_LeaseHeldByAnotherGateway_StopsWithCriticalAndExecutesNothing()
    {
        var store = new FakeRefundExecutionStore().Add(Approved());
        var lease = new FakeLease(store, FakeLease.HeldElsewhere);
        var executor = new FakeExecutor();
        var logs = new CapturingLoggerProvider();
        using var service = Service(store, executor, logs: logs, writer: new ProcessLocalWriter(), lease: lease);

        await service.StartAsync(Ct);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteTask!.WaitAsync(WaitLimit, Ct));
        await service.StopAsync(Ct);

        Assert.Contains("another Gateway instance", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(lease.Calls);
        Assert.Empty(store.ListCalls);
        Assert.Empty(store.ClaimCalls);
        Assert.Empty(executor.Calls);
        Assert.Contains(
            "Critical: Another Gateway instance executes refunds against its own in-memory marketplace", logs.AllText);
    }

    [Fact]
    public async Task Poll_LeaseCheckThrows_SkipsThatPollAndRunsTheNext()
    {
        var request = Approved();
        var store = new FakeRefundExecutionStore().Add(request);
        var lease = new FakeLease(store, new InvalidOperationException("secret-detail"));
        var executor = new FakeExecutor();
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, executor, () => !executor.Calls.IsEmpty, logs: logs, writer: new ProcessLocalWriter(), lease: lease);

        // The second hold still saw no list call: the poll whose check threw listed nothing.
        Assert.Equal([0, 0], lease.Calls.Take(2));
        Assert.Equal(request.Id, executor.Calls.First().Id);
        Assert.Contains("Error: The refund executor lease could not be checked (System.InvalidOperationException)", logs.AllText);
        Assert.DoesNotContain("secret-detail", logs.AllText);
    }

    [Fact]
    public async Task Poll_DecoratedProcessLocalWriter_StillHoldsTheLeaseAndStopsWhenHeldElsewhere()
    {
        var store = new FakeRefundExecutionStore().Add(Approved());
        var lease = new FakeLease(store, FakeLease.HeldElsewhere);
        var executor = new FakeExecutor();
        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logs));
        services.AddSampleMarketplaceWithRefunds();
        // A decorator (logging, metrics, retry) replaces the in-memory writer's registration and hides the marker.
        var registered = Assert.Single(services, service => service.ServiceType == typeof(IMarketplaceRefundWriter));
        services.Remove(registered);
        services.AddSingleton<IMarketplaceRefundWriter>(
            new DecoratingWriter((IMarketplaceRefundWriter)registered.ImplementationInstance!));
        services.AddSingleton<IRefundExecutionStore>(store);
        services.AddSingleton<IRefundExecutor>(executor);
        services.AddSingleton<IRefundExecutorLease>(lease);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options(TimeSpan.FromMilliseconds(20), 20));
        services.AddSingleton<RefundExecutionService>();
        await using var provider = services.BuildServiceProvider();
        Assert.IsNotAssignableFrom<IProcessLocalRefundWriter>(provider.GetRequiredService<IMarketplaceRefundWriter>());
        var service = provider.GetRequiredService<RefundExecutionService>();

        await service.StartAsync(Ct);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteTask!.WaitAsync(WaitLimit, Ct));
        await service.StopAsync(Ct);

        Assert.Contains("another Gateway instance", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(lease.Calls);
        Assert.Empty(store.ListCalls);
        Assert.Empty(executor.Calls);
        Assert.Contains(
            "Critical: Another Gateway instance executes refunds against its own in-memory marketplace", logs.AllText);
    }

    [Fact]
    public async Task Poll_SharedWriter_HoldsLeaseBeforeEveryListAndRequest()
    {
        var first = Approved();
        var second = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(second);
        var lease = new FakeLease(store) { Events = events };
        // A request that fails is still followed by a lease check before the next one. It fails once only: a request
        // failing just as the test stops the service would fault it (the failed-request catch skips during shutdown).
        var executor = new FakeExecutor
        {
            Events = events, FailOnce = true, Failures = { [first.Id] = new TimeoutException() },
        };

        await RunUntilAsync(store, executor, () => events.Count >= 12, writer: new SharedWriter(), lease: lease);

        Assert.Equal(
            ["lease", "list", "lease", Exec(first), "lease", Exec(second), "lease", "list", "lease", Exec(first), "lease", Exec(second)],
            events.Take(12).ToArray());
    }

    [Fact]
    public async Task Poll_SharedWriter_LeaseHeldElsewhere_StandsByAndTakesOverLater()
    {
        var first = Approved();
        var second = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(second);
        // Another Gateway holds the lease for two polls, then it goes away and this one takes it with token 6.
        var lease = new FakeLease(store, FakeLease.HeldElsewhere, FakeLease.HeldElsewhere, 6L) { Events = events };
        var executor = new FakeExecutor { Events = events };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, executor, () => executor.Calls.Any(call => call.Id == second.Id), logs: logs,
            writer: new SharedWriter(), lease: lease);

        Assert.Equal(
            ["lease", "lease", "lease", "list", "lease", Exec(first), "lease", Exec(second)],
            events.Take(8).ToArray());
        Assert.Equal([6L, 6L], executor.Tokens.Take(2).ToArray());
        Assert.Contains(
            "Debug: Another Gateway holds the refund executor lease; this instance stands by and checks again on the next poll.",
            logs.AllText);
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Critical:", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Poll_SharedWriter_LeaseLostMidBatch_StandsByWithoutStopping()
    {
        var first = Approved();
        var second = Approved();
        var third = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(second).Add(third);
        var lease = new FakeLease(store, 1L, 1L, FakeLease.HeldElsewhere) { Events = events };
        var executor = new FakeExecutor { Events = events };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, executor, () => executor.Calls.Any(call => call.Id == third.Id), logs: logs,
            writer: new SharedWriter(), lease: lease);

        // The first poll stopped before the second request; the next poll started over with the pre-list check.
        Assert.Equal(
            ["lease", "list", "lease", Exec(first), "lease", "lease", "list", "lease", Exec(first), "lease", Exec(second), "lease", Exec(third)],
            events.Take(13).ToArray());
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Critical:", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Poll_SharedWriter_LeaseCheckThrows_SkipsThatPollAndRunsTheNext()
    {
        var request = Approved();
        var store = new FakeRefundExecutionStore().Add(request);
        var lease = new FakeLease(store, new InvalidOperationException("secret-detail"));
        var executor = new FakeExecutor();
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, executor, () => !executor.Calls.IsEmpty, logs: logs, writer: new SharedWriter(), lease: lease);

        // The second hold still saw no list call: the poll whose check threw listed nothing.
        Assert.Equal([0, 0], lease.Calls.Take(2));
        Assert.Equal(request.Id, executor.Calls.First().Id);
        Assert.Contains("Error: The refund executor lease could not be checked (System.InvalidOperationException)", logs.AllText);
        Assert.DoesNotContain("secret-detail", logs.AllText);
    }

    [Fact]
    public async Task ProcessLocalWriter_PassesThePerRequestLeaseTokenToTheExecutor()
    {
        var first = Approved();
        var second = Approved();
        var third = Approved();
        var store = new FakeRefundExecutionStore().Add(first).Add(second).Add(third);
        // The check before the list gives 4, before the first request 5, then the lease is taken again with 9 (kept).
        var lease = new FakeLease(store, 4L, 5L, 9L);
        var executor = new FakeExecutor();

        await RunUntilAsync(store, executor, () => executor.Calls.Count >= 3, writer: new ProcessLocalWriter(), lease: lease);

        Assert.Equal([first.Id, second.Id, third.Id], executor.Calls.Take(3).Select(call => call.Id).ToArray());
        Assert.Equal([5L, 9L, 9L], executor.Tokens.Take(3).ToArray());
    }

    [Fact]
    public async Task SharedWriter_PassesThePerRequestLeaseTokenToTheExecutor()
    {
        var first = Approved();
        var second = Approved();
        var third = Approved();
        var store = new FakeRefundExecutionStore().Add(first).Add(second).Add(third);
        // The check before the list gives 4, before the first request 5, then the lease is taken again with 9 (kept).
        var lease = new FakeLease(store, 4L, 5L, 9L);
        var executor = new FakeExecutor();

        await RunUntilAsync(store, executor, () => executor.Calls.Count >= 3, writer: new SharedWriter(), lease: lease);

        Assert.Equal([first.Id, second.Id, third.Id], executor.Calls.Take(3).Select(call => call.Id).ToArray());
        Assert.Equal([5L, 9L, 9L], executor.Tokens.Take(3).ToArray());
        Assert.All(executor.Tokens, token => Assert.NotNull(token));
    }

    [Fact]
    public async Task Poll_WithRealExecutor_SharedWriterReceivesTheLeaseToken()
    {
        var request = Approved();
        var store = new FakeRefundExecutionStore().Add(request);
        var writer = new SharedWriter();
        var executor = RealExecutor(store, writer, TimeProvider.System);
        var lease = new FakeLease(store, 7L);

        await RunUntilAsync(store, executor, () => !writer.Calls.IsEmpty, writer: writer, lease: lease);

        var call = Assert.Single(writer.Calls);
        Assert.Equal(request.Id.ToString("N"), call.IdempotencyKey);
        Assert.Equal(7L, call.FencingToken);
        Assert.Equal(RefundRequestStatus.Executed, store.StatusOf(request.Id));
    }

    [Fact]
    public async Task Fenced_LogsCriticalAndStopsBeforeTheNextRequest()
    {
        var first = Approved();
        var fenced = Approved("globex");
        var third = Approved();
        var store = new FakeRefundExecutionStore().Add(first).Add(fenced).Add(third);
        var lease = new FakeLease(store, 3L);
        var executor = new FakeExecutor { Failures = { [fenced.Id] = new RefundFencedException() } };
        var logs = new CapturingLoggerProvider();
        using var service = Service(store, executor, logs: logs, writer: new ProcessLocalWriter(), lease: lease);

        await service.StartAsync(Ct);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteTask!.WaitAsync(WaitLimit, Ct));
        await service.StopAsync(Ct);

        Assert.Contains("fenced", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([first.Id, fenced.Id], executor.Calls.Select(call => call.Id).ToArray());
        Assert.Equal(3, lease.Calls.Count);
        Assert.Single(store.ListCalls);
        Assert.Contains(
            $"Critical: Refund request {fenced.Id} for tenant globex: the marketplace fenced the call", logs.AllText);
        Assert.DoesNotContain(new RefundFencedException().Message, logs.AllText);
        Assert.DoesNotContain("Exception", logs.AllText);
    }

    [Fact]
    public async Task Fenced_SharedWriter_LogsWarningAndStandsBy()
    {
        var first = Approved();
        var fenced = Approved("globex");
        var third = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(fenced).Add(third);
        // The re-check after the fenced call finds another Gateway holding the lease; it is back with token 4 on the next poll.
        var lease = new FakeLease(store, 3L, 3L, 3L, FakeLease.HeldElsewhere, 4L) { Events = events };
        var executor = new FakeExecutor
        {
            Events = events, FailOnce = true, Failures = { [fenced.Id] = new RefundFencedException() },
        };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, executor, () => executor.Calls.Any(call => call.Id == third.Id), logs: logs,
            writer: new SharedWriter(), lease: lease);

        // The fenced poll checked the lease once more and executed nothing after the fenced request; the next poll asked
        // the lease again and ran them all.
        Assert.Equal(
            [
                "lease", "list", "lease", Exec(first), "lease", Exec(fenced), "lease",
                "lease", "list", "lease", Exec(first), "lease", Exec(fenced), "lease", Exec(third),
            ],
            events.Take(15).ToArray());
        Assert.Equal([3L, 3L, 4L, 4L, 4L], executor.Tokens.Take(5).ToArray());
        var warning = Assert.Single(logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.Contains($"Refund request {fenced.Id} for tenant globex: the marketplace fenced the call", warning);
        Assert.Contains("stands by", warning);
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Critical:", StringComparison.Ordinal));
        Assert.DoesNotContain(new RefundFencedException().Message, logs.AllText);
        Assert.DoesNotContain("Exception", logs.AllText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_FencedDuringShutdown_LogsNoCriticalAndStopsCleanly(bool processLocal)
    {
        var store = new FakeRefundExecutionStore().Add(Approved());
        var executor = new FakeExecutor { WaitUntilCancelled = true, ThrowWhenCancelled = new RefundFencedException() };
        var logs = new CapturingLoggerProvider();
        IMarketplaceRefundWriter writer = processLocal ? new ProcessLocalWriter() : new SharedWriter();
        using var service = Service(store, executor, logs: logs, writer: writer, lease: new FakeLease(store, 2L));

        await service.StartAsync(Ct);
        await WaitUntilAsync(() => !executor.Calls.IsEmpty);
        await service.StopAsync(Ct).WaitAsync(WaitLimit, Ct);

        Assert.True(executor.ObservedCancellation);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Critical:", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.DoesNotContain("fenced", logs.AllText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Fenced_SharedWriter_StillHoldingTheLease_LogsCriticalAndStopsExecutionOnly()
    {
        var first = Approved();
        var fenced = Approved("globex");
        var third = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(fenced).Add(third);
        // Every check, the re-check after the fenced call included, answers the same token 3: the hold never broke.
        var lease = new FakeLease(store, 3L) { Events = events };
        var executor = new FakeExecutor { Events = events, Failures = { [fenced.Id] = new RefundFencedException() } };
        var logs = new CapturingLoggerProvider();
        using var service = Service(store, executor, logs: logs, writer: new SharedWriter(), lease: lease);

        await service.StartAsync(Ct);
        // The service ends by itself, without an exception.
        await service.ExecuteTask!.WaitAsync(WaitLimit, Ct);
        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);

        // Later polls would have come every 20 ms: none does, so no further lease, list or executor call.
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        await service.StopAsync(Ct);

        Assert.Equal(
            ["lease", "list", "lease", Exec(first), "lease", Exec(fenced), "lease"],
            events.ToArray());
        Assert.Equal([first.Id, fenced.Id], executor.Calls.Select(call => call.Id).ToArray());
        Assert.Equal(4, lease.Calls.Count);
        Assert.Single(store.ListCalls);
        var critical = Assert.Single(logs.Lines, line => line.StartsWith("Critical:", StringComparison.Ordinal));
        Assert.Contains($"Refund request {fenced.Id} for tenant globex: the marketplace fenced the call", critical);
        Assert.Contains("still holds the refund executor lease", critical);
        Assert.Contains("different database", critical);
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.DoesNotContain(new RefundFencedException().Message, logs.AllText);
        Assert.DoesNotContain("Exception", logs.AllText);
    }

    [Fact]
    public async Task Fenced_SharedWriter_StillHoldingTheLease_HostKeepsRunning()
    {
        var request = Approved("globex");
        var store = new FakeRefundExecutionStore().Add(request);
        var lease = new FakeLease(store, 3L);
        var executor = new FakeExecutor { Failures = { [request.Id] = new RefundFencedException() } };
        using var service = Service(store, executor, writer: new SharedWriter(), lease: lease);
        using var host = HostWith(service);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

        await host.StartAsync(Ct);
        await service.ExecuteTask!.WaitAsync(WaitLimit, Ct);
        // Give the host the same time it takes to react to a faulted service (see the process-local test below).
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);

        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task Fenced_ProcessLocalWriter_StillStopsTheHost()
    {
        var request = Approved("globex");
        var store = new FakeRefundExecutionStore().Add(request);
        var lease = new FakeLease(store, 3L);
        var executor = new FakeExecutor { Failures = { [request.Id] = new RefundFencedException() } };
        using var service = Service(store, executor, writer: new ProcessLocalWriter(), lease: lease);
        using var host = HostWith(service);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

        await host.StartAsync(Ct);
        await WaitUntilAsync(() => lifetime.ApplicationStopping.IsCancellationRequested);
        await host.StopAsync(Ct);

        Assert.True(service.ExecuteTask!.IsFaulted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_DuringLeaseRecheckAfterFence_EndsCleanly(bool recheckThrows)
    {
        var request = Approved("globex");
        var store = new FakeRefundExecutionStore().Add(request);
        // The list check and the request check answer 3; the re-check after the fenced call hangs until shutdown.
        var lease = new FakeLease(store, 3L, 3L, FakeLease.Hang)
        {
            ThrowWhenCancelled = recheckThrows ? new TimeoutException("secret-detail") : null,
        };
        var executor = new FakeExecutor { Failures = { [request.Id] = new RefundFencedException() } };
        var logs = new CapturingLoggerProvider();
        using var service = Service(store, executor, logs: logs, writer: new SharedWriter(), lease: lease);
        using var host = HostWith(service);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

        await host.StartAsync(Ct);
        await WaitUntilAsync(() => lease.Calls.Count == 3);
        await service.StopAsync(Ct).WaitAsync(WaitLimit, Ct);

        Assert.True(lease.HungCallCancelled);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
        Assert.Single(executor.Calls);
        AssertNothingAboveDebug(logs);
        Assert.DoesNotContain("fenced", logs.AllText, StringComparison.OrdinalIgnoreCase);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task Fenced_SharedWriter_LeaseRetakenWithNewToken_StandsBy()
    {
        var first = Approved();
        var fenced = Approved("globex");
        var third = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(fenced).Add(third);
        // The hold broke and was taken again: the re-check answers a newer token 5, kept afterwards.
        var lease = new FakeLease(store, 3L, 3L, 3L, 5L) { Events = events };
        var executor = new FakeExecutor
        {
            Events = events, FailOnce = true, Failures = { [fenced.Id] = new RefundFencedException() },
        };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, executor, () => executor.Calls.Any(call => call.Id == third.Id), logs: logs,
            writer: new SharedWriter(), lease: lease);

        Assert.Equal(
            [
                "lease", "list", "lease", Exec(first), "lease", Exec(fenced), "lease",
                "lease", "list", "lease", Exec(first), "lease", Exec(fenced), "lease", Exec(third),
            ],
            events.Take(15).ToArray());
        Assert.Equal([3L, 3L, 5L, 5L, 5L], executor.Tokens.Take(5).ToArray());
        var warning = Assert.Single(logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.Contains($"Refund request {fenced.Id} for tenant globex: the marketplace fenced the call", warning);
        Assert.Contains("stands by", warning);
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Critical:", StringComparison.Ordinal));
        Assert.DoesNotContain(new RefundFencedException().Message, logs.AllText);
    }

    [Fact]
    public async Task Fenced_SharedWriter_LeaseRecheckFails_StandsBy()
    {
        var first = Approved();
        var fenced = Approved("globex");
        var third = Approved();
        var events = new ConcurrentQueue<string>();
        var store = new FakeRefundExecutionStore { Events = events }.Add(first).Add(fenced).Add(third);
        // The re-check after the fenced call throws; later checks answer token 3 again.
        var lease = new FakeLease(store, 3L, 3L, 3L, new InvalidOperationException("secret-detail")) { Events = events };
        var executor = new FakeExecutor
        {
            Events = events, FailOnce = true, Failures = { [fenced.Id] = new RefundFencedException() },
        };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, executor, () => executor.Calls.Any(call => call.Id == third.Id), logs: logs,
            writer: new SharedWriter(), lease: lease);

        Assert.Equal(
            [
                "lease", "list", "lease", Exec(first), "lease", Exec(fenced), "lease",
                "lease", "list", "lease", Exec(first), "lease", Exec(fenced), "lease", Exec(third),
            ],
            events.Take(15).ToArray());
        var error = Assert.Single(logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal));
        Assert.Contains("The refund executor lease could not be checked (System.InvalidOperationException)", error);
        var warning = Assert.Single(logs.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.Contains($"Refund request {fenced.Id} for tenant globex: the marketplace fenced the call", warning);
        Assert.Contains("stands by", warning);
        Assert.DoesNotContain(logs.Lines, line => line.StartsWith("Critical:", StringComparison.Ordinal));
        Assert.DoesNotContain("secret-detail", logs.AllText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_ExecutorThrowsAfterShutdown_EndsCleanly(bool processLocal)
    {
        var store = new FakeRefundExecutionStore().Add(Approved());
        var executor = new FakeExecutor { WaitUntilCancelled = true, ThrowWhenCancelled = new TimeoutException("secret-detail") };
        var logs = new CapturingLoggerProvider();
        IMarketplaceRefundWriter writer = processLocal ? new ProcessLocalWriter() : new SharedWriter();
        using var service = Service(store, executor, logs: logs, writer: writer, lease: new FakeLease(store, 2L));

        await service.StartAsync(Ct);
        await WaitUntilAsync(() => !executor.Calls.IsEmpty);
        await service.StopAsync(Ct).WaitAsync(WaitLimit, Ct);

        Assert.True(executor.ObservedCancellation);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        AssertNothingAboveDebug(logs);
    }

    [Fact]
    public async Task Stop_LeaseCheckThrowsAfterShutdown_EndsCleanly()
    {
        var store = new FakeRefundExecutionStore().Add(Approved());
        var lease = new FakeLease(store, FakeLease.Hang) { ThrowWhenCancelled = new TimeoutException("secret-detail") };
        var executor = new FakeExecutor();
        var logs = new CapturingLoggerProvider();
        using var service = Service(store, executor, logs: logs, writer: new SharedWriter(), lease: lease);

        await service.StartAsync(Ct);
        await WaitUntilAsync(() => !lease.Calls.IsEmpty);
        await service.StopAsync(Ct).WaitAsync(WaitLimit, Ct);

        Assert.True(lease.HungCallCancelled);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(store.ListCalls);
        Assert.Empty(executor.Calls);
        AssertNothingAboveDebug(logs);
    }

    [Fact]
    public async Task Stop_ListThrowsAfterShutdown_EndsCleanly()
    {
        var store = new FakeRefundExecutionStore { HangThenThrow = new TimeoutException("secret-detail") }.Add(Approved());
        var executor = new FakeExecutor();
        var logs = new CapturingLoggerProvider();
        using var service = Service(store, executor, logs: logs, writer: new SharedWriter(), lease: new FakeLease(store, 2L));

        await service.StartAsync(Ct);
        await WaitUntilAsync(() => !store.ListCalls.IsEmpty);
        await service.StopAsync(Ct).WaitAsync(WaitLimit, Ct);

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(executor.Calls);
        AssertNothingAboveDebug(logs);
    }

    [Fact]
    public void Gateway_ExecutionDisabled_RegistersNoService()
    {
        // GatewayAppFactory sets Refunds:Execution:Enabled=false over the Development setting.
        Assert.DoesNotContain(_factory.Services.GetServices<IHostedService>(), service => service is RefundExecutionService);
        Assert.False(_factory.Services.GetRequiredService<IOptions<RefundOptions>>().Value.Execution.Enabled);

        // The executor and its dependencies are still registered and resolvable.
        Assert.IsType<RefundExecutor>(_factory.Services.GetRequiredService<IRefundExecutor>());
        Assert.IsType<PostgresRefundExecutionStore>(_factory.Services.GetRequiredService<IRefundExecutionStore>());
        Assert.Same(
            _factory.Services.GetRequiredService<IMarketplaceReader>(),
            _factory.Services.GetRequiredService<IMarketplaceRefundWriter>());
        Assert.Same(
            _factory.Services.GetRequiredService<IMarketplaceRefundWriter>(),
            _factory.Services.GetRequiredService<IProcessLocalRefundWriter>());
        Assert.IsType<PostgresRefundExecutorLease>(_factory.Services.GetRequiredService<IRefundExecutorLease>());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void AddRefundExecution_RegistersServiceOnlyWhenEnabled(string? enabled, bool registered)
    {
        var settings = new Dictionary<string, string?>();
        if (enabled is not null)
        {
            settings["Refunds:Execution:Enabled"] = enabled;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();

        services.AddRefundExecution(configuration);

        Assert.Equal(
            registered,
            services.Any(service => service.ServiceType == typeof(IHostedService) && service.ImplementationType == typeof(RefundExecutionService)));
        Assert.Contains(services, service => service.ServiceType == typeof(IRefundExecutor));
        Assert.Contains(services, service => service.ServiceType == typeof(IRefundExecutionStore));
        Assert.Equal(
            ServiceLifetime.Singleton,
            Assert.Single(services, service => service.ServiceType == typeof(IRefundExecutorLease)).Lifetime);
    }

    [Fact]
    public void DevelopmentSettings_EnableExecution()
    {
        var file = Path.Combine(FindRepoRoot(), "src", "Gateway", "appsettings.Development.json");
        var configuration = new ConfigurationBuilder().AddJsonFile(file, optional: false).Build();

        Assert.True(RefundExecutionServiceCollectionExtensions.IsEnabled(configuration));
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SupportPilot.sln")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"No directory from '{AppContext.BaseDirectory}' upwards contains SupportPilot.sln.");
    }

    private static ApprovedRefund Approved(string tenantId = "acme") =>
        new(Guid.CreateVersion7(), tenantId, Guid.CreateVersion7(), "usr-1001", "ord-1001", ["pay-1001"], 450.00m, "USD", RefundRequestKind.Refund, 450.00m);

    private static string Exec(ApprovedRefund request) => $"exec {request.Id}";

    private static IOptions<RefundOptions> Options(TimeSpan pollInterval, int batchSize, TimeSpan? requestTimeout = null)
    {
        var options = new RefundOptions();
        options.Execution.PollInterval = pollInterval;
        options.Execution.BatchSize = batchSize;
        if (requestTimeout is not null)
        {
            options.Execution.RequestTimeout = requestTimeout.Value;
        }

        return Microsoft.Extensions.Options.Options.Create(options);
    }

    private static RefundExecutionService Service(
        IRefundExecutionStore store,
        IRefundExecutor executor,
        int batchSize = 20,
        CapturingLoggerProvider? logs = null,
        IMarketplaceRefundWriter? writer = null,
        IRefundExecutorLease? lease = null,
        TimeProvider? timeProvider = null,
        TimeSpan? requestTimeout = null)
    {
        var loggerFactory = LoggerFactory.Create(builder =>
        {
            if (logs is not null)
            {
                builder.AddProvider(logs).SetMinimumLevel(LogLevel.Debug);
            }
        });
        return new RefundExecutionService(
            store, executor, writer is IProcessLocalRefundWriter processLocal ? [processLocal] : [], lease ?? new FakeLease(),
            timeProvider ?? TimeProvider.System,
            Options(TimeSpan.FromMilliseconds(20), batchSize, requestTimeout), loggerFactory.CreateLogger<RefundExecutionService>());
    }

    private static IHost HostWith(RefundExecutionService service) =>
        new HostBuilder()
            .ConfigureServices(services => services
                .Configure<HostOptions>(options =>
                    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost)
                .AddSingleton<IHostedService>(service))
            .Build();

    private static RefundExecutor RealExecutor(IRefundExecutionStore store, IMarketplaceRefundWriter writer, TimeProvider clock) =>
        new(store, writer, clock, Options(TimeSpan.FromMilliseconds(20), 20), LoggerFactory.Create(_ => { }).CreateLogger<RefundExecutor>());

    private static async Task RunUntilAsync(
        IRefundExecutionStore store,
        IRefundExecutor executor,
        Func<bool> condition,
        int batchSize = 20,
        CapturingLoggerProvider? logs = null,
        IMarketplaceRefundWriter? writer = null,
        IRefundExecutorLease? lease = null,
        TimeProvider? timeProvider = null,
        TimeSpan? requestTimeout = null)
    {
        using var service = Service(store, executor, batchSize, logs, writer, lease, timeProvider, requestTimeout);
        await service.StartAsync(Ct);
        try
        {
            await WaitUntilAsync(condition);
        }
        finally
        {
            await service.StopAsync(Ct);
        }

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
    }

    private static void AssertNothingAboveDebug(CapturingLoggerProvider logs)
    {
        Assert.All(
            logs.Lines,
            line => Assert.True(
                line.StartsWith("Debug:", StringComparison.Ordinal) || line.StartsWith("Trace:", StringComparison.Ordinal),
                line));
        Assert.DoesNotContain("secret-detail", logs.AllText);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>
    /// Records each call; throws the configured exception for an id (only the first time with <see cref="FailOnce"/>), or
    /// waits until cancelled and then rethrows, or throws <see cref="ThrowWhenCancelled"/> when it is set.
    /// </summary>
    private sealed class FakeExecutor : IRefundExecutor
    {
        public ConcurrentQueue<(Guid Id, string TenantId)> Calls { get; } = new();

        /// <summary>The fencing token of each call, in call order.</summary>
        public ConcurrentQueue<long?> Tokens { get; } = new();

        public Dictionary<Guid, Exception> Failures { get; } = new();

        public bool WaitUntilCancelled { get; init; }

        /// <summary>With <see cref="WaitUntilCancelled"/>, the exception thrown once the call is cancelled.</summary>
        public Exception? ThrowWhenCancelled { get; init; }

        /// <summary>When set, each configured failure is thrown on the first call for its id only.</summary>
        public bool FailOnce { get; init; }

        /// <summary>When set, each call adds "exec &lt;id&gt;", so a test can order it among other fakes' calls.</summary>
        public ConcurrentQueue<string>? Events { get; init; }

        public bool ObservedCancellation { get; private set; }

        public async Task<RefundExecutionOutcome> ExecuteAsync(Guid id, string tenantId, long? fencingToken, CancellationToken cancellationToken)
        {
            Calls.Enqueue((id, tenantId));
            Tokens.Enqueue(fencingToken);
            Events?.Enqueue($"exec {id}");
            if (WaitUntilCancelled)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    ObservedCancellation = cancellationToken.IsCancellationRequested;
                    if (ThrowWhenCancelled is not null)
                    {
                        throw ThrowWhenCancelled;
                    }

                    throw;
                }
            }

            if (Failures.TryGetValue(id, out var failure))
            {
                if (FailOnce)
                {
                    Failures.Remove(id);
                }

                throw failure;
            }

            return new RefundExecutionOutcome(new RefundClaimResult.Skipped());
        }
    }

    /// <summary>
    /// Answers each <see cref="TryHoldAsync"/> with the next queued result: a token (the last token returned, 1 at first,
    /// once they run out), null for <see cref="HeldElsewhere"/>, the exception thrown, or for <see cref="Hang"/> a wait
    /// until the call is cancelled, which then rethrows, or throws <see cref="ThrowWhenCancelled"/> when it is set.
    /// </summary>
    private sealed class FakeLease(FakeRefundExecutionStore? store = null, params object[] results) : IRefundExecutorLease
    {
        /// <summary>A result that waits until the call's token is cancelled.</summary>
        public static readonly object Hang = new();

        /// <summary>A result that says another instance holds the lease (null).</summary>
        public static readonly object HeldElsewhere = new();

        private long _lastToken = 1;

        public ConcurrentQueue<object> Results { get; } = new(results);

        /// <summary>For each call, how many list calls the store had seen before it.</summary>
        public ConcurrentQueue<int> Calls { get; } = new();

        /// <summary>When set, each call adds "lease", so a test can order it among other fakes' calls.</summary>
        public ConcurrentQueue<string>? Events { get; init; }

        public bool HungCallCancelled { get; private set; }

        /// <summary>With <see cref="Hang"/>, the exception thrown once the call is cancelled.</summary>
        public Exception? ThrowWhenCancelled { get; init; }

        public async Task<long?> TryHoldAsync(CancellationToken cancellationToken)
        {
            Calls.Enqueue(store?.ListCalls.Count ?? 0);
            Events?.Enqueue("lease");
            if (!Results.TryDequeue(out var result))
            {
                return _lastToken;
            }

            if (result == Hang)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    HungCallCancelled = cancellationToken.IsCancellationRequested;
                    if (ThrowWhenCancelled is not null)
                    {
                        throw ThrowWhenCancelled;
                    }

                    throw;
                }
            }

            if (result is Exception exception)
            {
                throw exception;
            }

            if (result == HeldElsewhere)
            {
                return null;
            }

            _lastToken = (long)result;
            return _lastToken;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A writer whose idempotency records are shared between processes: losing the lease means standing by.</summary>
    private class SharedWriter : IMarketplaceRefundWriter
    {
        public ConcurrentQueue<PaymentRefund> Calls { get; } = new();

        public HashSet<string> FailingKeys { get; } = new();

        public Task<PaymentRefundResult> RefundPaymentsAsync(PaymentRefund refund, CancellationToken cancellationToken)
        {
            Calls.Enqueue(refund);
            if (FailingKeys.Contains(refund.IdempotencyKey))
            {
                throw new TimeoutException("backend timed out");
            }

            return Task.FromResult<PaymentRefundResult>(
                new PaymentRefundResult.Refunded(refund.PaymentIds, refund.Amount, refund.Currency, Replayed: false));
        }
    }

    /// <summary>Wraps another writer, the way a logging, metrics or retry decorator would; it is no marker itself.</summary>
    private sealed class DecoratingWriter(IMarketplaceRefundWriter inner) : IMarketplaceRefundWriter
    {
        public Task<PaymentRefundResult> RefundPaymentsAsync(PaymentRefund refund, CancellationToken cancellationToken) =>
            inner.RefundPaymentsAsync(refund, cancellationToken);
    }

    /// <summary>A writer whose state lives in this process only, like the in-memory sample marketplace.</summary>
    private sealed class ProcessLocalWriter : SharedWriter, IProcessLocalRefundWriter
    {
    }
}
