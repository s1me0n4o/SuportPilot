using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Tests.Refunds.Execution;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Gateway.Tickets.Outbox;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets.Outbox;

public class TicketOutboxRelayServiceTests
{
    private const string SecretDetail = "secret-detail";
    private const string Subject = "Outbox subject";
    private const string Body = "Outbox body: my order never arrived.";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-09T10:15:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Poll_PublishesClaimedTicketsInOrderAndCommits()
    {
        var newest = Ticket(Now.AddMinutes(-1), "globex");
        var oldest = Ticket(Now.AddMinutes(-3));
        var middle = Ticket(Now.AddMinutes(-2));
        var store = new FakeTicketOutboxStore().Add(newest, oldest, middle);
        var publisher = new FakeTicketPublisher();
        var clock = new FakeTimeProvider(Now);

        await RunUntilAsync(store, publisher, () => store.Published.Count == 3, timeProvider: clock);

        Assert.Equal([oldest, middle, newest], publisher.Messages);
        var batch = store.Batches.First();
        Assert.Equal([oldest, middle, newest], batch.Tickets);
        Assert.Equal([oldest.TicketId, middle.TicketId, newest.TicketId], batch.Marks.Select(mark => mark.Id));
        Assert.All(batch.Marks, mark => Assert.Equal(Now, mark.PublishedAt));
        // publish, mark, publish, mark, publish, mark, commit.
        var marks = batch.Marks.Select(mark => mark.Sequence).ToArray();
        long[] order =
        [
            publisher.Sequences[0], marks[0], publisher.Sequences[1], marks[1], publisher.Sequences[2], marks[2],
            batch.CommitSequence!.Value,
        ];
        Assert.Equal(order.Order(), order);
        Assert.True(batch.Committed);
        Assert.True(batch.Disposed);
        Assert.Equal([oldest.TicketId, middle.TicketId, newest.TicketId], store.Published);
    }

    [Fact]
    public async Task Poll_ClaimsWithCutoffAndBatchSize()
    {
        var store = new FakeTicketOutboxStore();
        var clock = new FakeTimeProvider(Now);

        await RunUntilAsync(
            store, new FakeTicketPublisher(), () => store.ClaimCalls.Count >= 2,
            batchSize: 7, dependencyTimeout: TimeSpan.FromSeconds(3), timeProvider: clock);

        Assert.All(store.ClaimCalls, call => Assert.Equal((Now.AddSeconds(-3), 7), call));
    }

    [Fact]
    public async Task Poll_TicketNewerThanCutoff_IsNotPublishedUntilItIsOldEnough()
    {
        var clock = new FakeTimeProvider(Now);
        var recent = Ticket(Now.AddSeconds(-1));
        var store = new FakeTicketOutboxStore().Add(recent);
        var publisher = new FakeTicketPublisher();
        using var service = Service(store, publisher, dependencyTimeout: TimeSpan.FromSeconds(5), timeProvider: clock);

        await service.StartAsync(Ct);
        try
        {
            await WaitUntilAsync(() => store.ClaimCalls.Count >= 2);
            Assert.Empty(publisher.Messages);

            // Its inline publish can no longer be running: the relay picks it up.
            clock.Now = Now.AddSeconds(4);
            await WaitUntilAsync(() => store.IsPublished(recent.TicketId));
        }
        finally
        {
            await service.StopAsync(Ct);
        }

        Assert.Equal([recent], publisher.Messages);
    }

    [Fact]
    public async Task Poll_PublishFails_StopsBatchCommitsPublishedAndRetriesNextPoll()
    {
        var first = Ticket(Now.AddMinutes(-3));
        var failing = Ticket(Now.AddMinutes(-2), "globex");
        var last = Ticket(Now.AddMinutes(-1));
        var store = new FakeTicketOutboxStore().Add(first, failing, last);
        var publisher = new FakeTicketPublisher { FailOnce = { [failing.TicketId] = new InvalidOperationException(SecretDetail) } };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, publisher, () => store.Published.Count == 3, logs: logs);

        // The first poll stops at the failure: the last ticket is not published in it.
        Assert.Equal(
            [first.TicketId, failing.TicketId, failing.TicketId, last.TicketId],
            publisher.Messages.Select(message => message.TicketId));
        var firstBatch = store.Batches.First();
        Assert.Equal([first.TicketId], firstBatch.Marks.Select(mark => mark.Id));
        Assert.True(firstBatch.Committed);
        Assert.True(firstBatch.Disposed);
        var secondBatch = store.Batches.Skip(1).First();
        Assert.Equal([failing.TicketId, last.TicketId], secondBatch.Marks.Select(mark => mark.Id));
        Assert.True(secondBatch.Committed);
        Assert.Equal([first.TicketId, failing.TicketId, last.TicketId], store.Published);

        var warning = Assert.Single(logs.Lines, line => line.Contains("could not be published", StringComparison.Ordinal));
        Assert.StartsWith("Warning:", warning, StringComparison.Ordinal);
        Assert.Contains(
            $"Ticket {failing.TicketId} for tenant globex could not be published ({typeof(InvalidOperationException).FullName})",
            warning);
        AssertNoSecretsLogged(logs);
    }

    [Fact]
    public async Task Poll_PublishTimesOut_TreatedAsFailure()
    {
        var hanging = Ticket(Now.AddMinutes(-2));
        var next = Ticket(Now.AddMinutes(-1));
        var store = new FakeTicketOutboxStore().Add(hanging, next);
        var publisher = new FakeTicketPublisher { HangOnce = { [hanging.TicketId] = true } };
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, publisher, () => store.Published.Count == 2, logs: logs, dependencyTimeout: TimeSpan.FromMilliseconds(200));

        Assert.True(publisher.ObservedCancellation);
        Assert.Equal(
            [hanging.TicketId, hanging.TicketId, next.TicketId],
            publisher.Messages.Select(message => message.TicketId));
        var firstBatch = store.Batches.First();
        Assert.Empty(firstBatch.Marks);
        Assert.False(firstBatch.Committed);
        Assert.True(firstBatch.Disposed);
        var warning = Assert.Single(logs.Lines, line => line.Contains("could not be published", StringComparison.Ordinal));
        Assert.Contains($"Ticket {hanging.TicketId} for tenant acme could not be published (", warning);
        Assert.Contains("Canceled", warning);
        AssertNoSecretsLogged(logs);
    }

    [Fact]
    public async Task Poll_ClaimFails_NextPollRuns()
    {
        var ticket = Ticket(Now.AddMinutes(-1));
        var store = new FakeTicketOutboxStore().Add(ticket);
        store.ClaimFailures.Enqueue(new InvalidOperationException(SecretDetail));
        var publisher = new FakeTicketPublisher();
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, publisher, () => store.IsPublished(ticket.TicketId), logs: logs);

        Assert.True(store.ClaimCalls.Count >= 2);
        Assert.Equal([ticket], publisher.Messages);
        var warning = Assert.Single(logs.Lines, line => line.Contains("could not be claimed", StringComparison.Ordinal));
        Assert.Equal(
            $"Warning: Unpublished tickets could not be claimed ({typeof(InvalidOperationException).FullName}); retrying on the next poll. ",
            warning);
        AssertNoSecretsLogged(logs);
    }

    [Fact]
    public async Task Poll_ClaimTimesOut_NextPollRuns()
    {
        var ticket = Ticket(Now.AddMinutes(-1));
        var store = new FakeTicketOutboxStore { HangOnNextClaim = true }.Add(ticket);
        var publisher = new FakeTicketPublisher();
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(
            store, publisher, () => store.IsPublished(ticket.TicketId), logs: logs, dependencyTimeout: TimeSpan.FromMilliseconds(200));

        Assert.True(store.ObservedClaimCancellation);
        Assert.Equal([ticket], publisher.Messages);
        Assert.Single(logs.Lines, line => line.Contains("could not be claimed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Poll_CommitFails_NextPollRuns()
    {
        var ticket = Ticket(Now.AddMinutes(-1));
        var store = new FakeTicketOutboxStore().Add(ticket);
        store.CommitFailures.Enqueue(new InvalidOperationException(SecretDetail));
        var publisher = new FakeTicketPublisher();
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, publisher, () => store.IsPublished(ticket.TicketId), logs: logs);

        // At-least-once: the ticket whose mark was not committed is published again.
        Assert.Equal([ticket, ticket], publisher.Messages);
        Assert.False(store.Batches.First().Committed);
        Assert.True(store.Batches.First().Disposed);
        var warning = Assert.Single(logs.Lines, line => line.Contains("could not be committed", StringComparison.Ordinal));
        Assert.Contains(
            $"The marks of 1 published ticket(s) could not be committed ({typeof(InvalidOperationException).FullName})", warning);
        AssertNoSecretsLogged(logs);
    }

    [Fact]
    public async Task Poll_MarkFails_StopsBatchAndNextPollRepublishes()
    {
        var first = Ticket(Now.AddMinutes(-2));
        var second = Ticket(Now.AddMinutes(-1));
        var store = new FakeTicketOutboxStore().Add(first, second);
        store.MarkFailures.Enqueue(new InvalidOperationException(SecretDetail));
        var publisher = new FakeTicketPublisher();
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, publisher, () => store.Published.Count == 2, logs: logs);

        Assert.Equal([first, first, second], publisher.Messages);
        Assert.False(store.Batches.First().Committed);
        var warning = Assert.Single(logs.Lines, line => line.Contains("was published but not marked", StringComparison.Ordinal));
        Assert.Contains($"Ticket {first.TicketId} for tenant acme was published but not marked ({typeof(InvalidOperationException).FullName})", warning);
        AssertNoSecretsLogged(logs);
    }

    [Fact]
    public async Task Poll_NothingToPublish_DoesNotCommit()
    {
        var store = new FakeTicketOutboxStore();
        var logs = new CapturingLoggerProvider();

        await RunUntilAsync(store, new FakeTicketPublisher(), () => store.Batches.Count(batch => batch.Disposed) >= 2, logs: logs);

        Assert.All(store.Batches.Where(batch => batch.Disposed), batch => Assert.Null(batch.CommitSequence));
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task Stop_DuringPublish_EndsWithoutErrorLog()
    {
        var ticket = Ticket(Now.AddMinutes(-1));
        var store = new FakeTicketOutboxStore().Add(ticket);
        var publisher = new FakeTicketPublisher { WaitUntilCancelled = true };
        var logs = new CapturingLoggerProvider();
        using var service = Service(store, publisher, logs: logs, dependencyTimeout: TimeSpan.FromMinutes(1));

        await service.StartAsync(Ct);
        await WaitUntilAsync(() => publisher.Messages.Count > 0);
        await service.StopAsync(Ct).WaitAsync(WaitLimit, Ct);

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.True(publisher.ObservedCancellation);
        var batch = Assert.Single(store.Batches);
        Assert.Empty(batch.Marks);
        Assert.False(batch.Committed);
        Assert.True(batch.Disposed);
        Assert.False(store.IsPublished(ticket.TicketId));
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public void IsEnabled_DefaultsToTrue()
    {
        Assert.True(TicketOutboxRelayService.IsEnabled(Configuration()));
        Assert.True(TicketOutboxRelayService.IsEnabled(Configuration(("Tickets:Outbox:Enabled", "true"))));
        Assert.False(TicketOutboxRelayService.IsEnabled(Configuration(("Tickets:Outbox:Enabled", "false"))));
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();

    private static TicketSubmitted Ticket(DateTimeOffset createdAt, string tenantId = "acme") =>
        new(Guid.CreateVersion7(), tenantId, "user-42", Subject, Body, createdAt);

    private static TicketOutboxRelayService Service(
        FakeTicketOutboxStore store,
        FakeTicketPublisher publisher,
        int batchSize = 50,
        CapturingLoggerProvider? logs = null,
        TimeSpan? dependencyTimeout = null,
        TimeProvider? timeProvider = null)
    {
        var loggerFactory = LoggerFactory.Create(builder =>
        {
            if (logs is not null)
            {
                builder.AddProvider(logs).SetMinimumLevel(LogLevel.Debug);
            }
        });
        var ticketOptions = new TicketOptions { DependencyTimeout = dependencyTimeout ?? TimeSpan.FromSeconds(5) };
        // A short poll interval (below the validated minimum) keeps the tests fast; nothing depends on its exact length.
        var outboxOptions = new TicketOutboxOptions { PollInterval = TimeSpan.FromMilliseconds(20), BatchSize = batchSize };
        return new TicketOutboxRelayService(
            store,
            publisher,
            timeProvider ?? new FakeTimeProvider(Now),
            Options.Create(ticketOptions),
            Options.Create(outboxOptions),
            loggerFactory.CreateLogger<TicketOutboxRelayService>());
    }

    private static async Task RunUntilAsync(
        FakeTicketOutboxStore store,
        FakeTicketPublisher publisher,
        Func<bool> condition,
        int batchSize = 50,
        CapturingLoggerProvider? logs = null,
        TimeSpan? dependencyTimeout = null,
        TimeProvider? timeProvider = null)
    {
        using var service = Service(store, publisher, batchSize, logs, dependencyTimeout, timeProvider);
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

    private static void AssertNoSecretsLogged(CapturingLoggerProvider logs)
    {
        Assert.DoesNotContain(SecretDetail, logs.AllText);
        Assert.DoesNotContain(Subject, logs.AllText);
        Assert.DoesNotContain(Body, logs.AllText);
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
}
