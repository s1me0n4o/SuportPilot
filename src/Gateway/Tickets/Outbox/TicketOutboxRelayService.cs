using Microsoft.Extensions.Options;

namespace SupportPilot.Gateway.Tickets.Outbox;

/// <summary>
/// The ticket outbox relay. Every <see cref="TicketOutboxOptions.PollInterval"/>, claims up to
/// <see cref="TicketOutboxOptions.BatchSize"/> Pending tickets that are not marked published and were created at least
/// <see cref="TicketOptions.DependencyTimeout"/> ago (so an inline publish of <c>POST /tickets</c> that may still be
/// running is left alone), publishes them oldest first and marks each one after its publish, then commits the marks.
/// Registered only when <see cref="TicketOutboxOptions.Enabled"/> is set (the default).
/// </summary>
/// <remarks>
/// Delivery is at-least-once: a ticket whose publish reached the broker but whose mark was not committed is published
/// again on a later poll, and the AgentWorker skips a ticket that is no longer Pending. The first publish that fails or
/// times out ends the publishing for that poll (the broker is likely down); what was marked before it is still
/// committed, and the rest waits for the next poll. A failed claim, mark or commit is logged with the exception type
/// only (never its message, the subject or the body) and the next poll still runs. A call that fails once shutdown has
/// begun ends the service without logging; no exception escapes <see cref="ExecuteAsync"/>.
/// </remarks>
public sealed partial class TicketOutboxRelayService : BackgroundService
{
    private readonly ITicketOutboxStore _store;
    private readonly ITicketPublisher _publisher;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _dependencyTimeout;
    private readonly TicketOutboxOptions _options;
    private readonly ILogger<TicketOutboxRelayService> _logger;

    public TicketOutboxRelayService(
        ITicketOutboxStore store,
        ITicketPublisher publisher,
        TimeProvider timeProvider,
        IOptions<TicketOptions> ticketOptions,
        IOptions<TicketOutboxOptions> outboxOptions,
        ILogger<TicketOutboxRelayService> logger)
    {
        _store = store;
        _publisher = publisher;
        _timeProvider = timeProvider;
        _dependencyTimeout = ticketOptions.Value.DependencyTimeout;
        _options = outboxOptions.Value;
        _logger = logger;
    }

    /// <summary>Whether <c>Tickets:Outbox:Enabled</c> is set; true when it is missing.</summary>
    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetSection(TicketOutboxOptions.SectionName).GetValue(nameof(TicketOutboxOptions.Enabled), true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();

        using var timer = new PeriodicTimer(_options.PollInterval, _timeProvider);
        try
        {
            do
            {
                try
                {
                    await PollAsync(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    // Not expected (every backend call is guarded): the relay keeps running.
                    LogPollFailed(_logger, exception.GetType().FullName);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task PollAsync(CancellationToken stoppingToken)
    {
        ITicketOutboxBatch batch;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(_dependencyTimeout);
            batch = await _store.ClaimAsync(_timeProvider.GetUtcNow() - _dependencyTimeout, _options.BatchSize, timeout.Token);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogNotClaimed(_logger, exception.GetType().FullName);
            return;
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Failed after shutdown began: the service ends like any other shutdown.
            return;
        }

        try
        {
            await PublishAndCommitAsync(batch, stoppingToken);
        }
        finally
        {
            try
            {
                // Without a commit this rolls back: nothing is marked, and a later poll publishes those tickets again.
                await batch.DisposeAsync();
            }
            catch (Exception)
            {
                // Best effort: a broken connection has rolled the transaction back already.
            }
        }
    }

    private async Task PublishAndCommitAsync(ITicketOutboxBatch batch, CancellationToken stoppingToken)
    {
        var marked = 0;
        foreach (var ticket in batch.Tickets)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(_dependencyTimeout);
                await _publisher.PublishAsync(ticket, timeout.Token);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // The broker is likely down: the rest of the batch waits for the next poll.
                LogNotPublished(_logger, ticket.TicketId, ticket.TenantId, exception.GetType().FullName);
                break;
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(_dependencyTimeout);
                await batch.MarkPublishedAsync(ticket.TicketId, _timeProvider.GetUtcNow(), timeout.Token);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogNotMarked(_logger, ticket.TicketId, ticket.TenantId, exception.GetType().FullName);
                break;
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            marked++;
        }

        if (marked == 0)
        {
            return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(_dependencyTimeout);
            await batch.CommitAsync(timeout.Token);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogNotCommitted(_logger, marked, exception.GetType().FullName);
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Failed after shutdown began: those tickets are published again after the restart.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unpublished tickets could not be claimed ({ErrorType}); retrying on the next poll.")]
    private static partial void LogNotClaimed(ILogger logger, string? errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ticket {TicketId} for tenant {TenantId} could not be published ({ErrorType}); the outbox relay retries it on the next poll.")]
    private static partial void LogNotPublished(ILogger logger, Guid ticketId, string tenantId, string? errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ticket {TicketId} for tenant {TenantId} was published but not marked ({ErrorType}); the outbox relay may publish it again.")]
    private static partial void LogNotMarked(ILogger logger, Guid ticketId, string tenantId, string? errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The marks of {Count} published ticket(s) could not be committed ({ErrorType}); the outbox relay publishes them again on a later poll.")]
    private static partial void LogNotCommitted(ILogger logger, int count, string? errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "An outbox relay poll failed ({ErrorType}); retrying on the next poll.")]
    private static partial void LogPollFailed(ILogger logger, string? errorType);
}
