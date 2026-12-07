using Microsoft.Extensions.Options;
using SupportPilot.Marketplace;

namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// Every <see cref="RefundExecutionOptions.PollInterval"/>, lists up to <see cref="RefundExecutionOptions.BatchSize"/>
/// due Approved refund requests and executes them one at a time. A request that fails (an exception or a timeout) is
/// logged and the batch goes on; it stays Approved with its attempt counted, so a later poll retries it after its
/// backoff, behind newer requests. A failed list call is logged and the next poll still runs. Registered only when
/// <see cref="RefundExecutionOptions.Enabled"/> is set.
/// </summary>
/// <remarks>
/// With every refund writer, the service holds the <see cref="IRefundExecutorLease"/> before every list and again before
/// every request, so an instance that lost the lease mid-batch makes no further backend call in that poll. The fencing
/// token from the check just before a request goes with that request to the marketplace, which refuses (fences) a call
/// whose token is older than one it has seen. When the lease cannot be checked (for example the database is down), the
/// rest of that poll is skipped; requests it did not reach stay Approved without a counted attempt.
/// <para>
/// What happens when another Gateway holds the lease, or the marketplace fences a call, depends on whether an
/// <see cref="IProcessLocalRefundWriter"/> is registered (a refund writer whose idempotency records live in this process
/// only). The registration decides, not the type of the resolved <see cref="IMarketplaceRefundWriter"/>, so a decorator
/// around the writer cannot turn the hard stop off. With a process-local writer the service logs Critical and throws,
/// which stops the host: two processes would each refund once with the same key. With a shared writer (such as
/// <c>PostgresRefundLedgerWriter</c>) the Gateway stands by: it skips the rest of that poll, asks the lease again on the
/// next one, and takes over when the holder goes away.
/// </para>
/// <para>
/// When a shared writer's call is fenced, the service checks the lease once more. If it still holds the lease with the
/// token it sent, its hold never broke, so no other Gateway can have taken this lease: the newer token came from another
/// token source (a Gateway that takes the lease from a different database, or a reset fencing-token sequence). It logs
/// Critical once and ends <see cref="ExecuteAsync"/> normally: refund execution stays off in this Gateway until it is
/// restarted, with no further lease, list or refund call, while the host and the rest of the Gateway (ticket intake, the
/// refund request and approval API, health checks) keep running. No exception escapes, so
/// <see cref="BackgroundServiceExceptionBehavior"/> plays no part. Any other answer (another holder, a newer token of its
/// own, or a check that fails) keeps the stand-by.
/// </para>
/// <para>
/// A backend call (the lease check, the list or a request) that fails once shutdown has begun, fenced or not, ends the
/// poll without logging, so the service always ends like any other shutdown.
/// </para>
/// </remarks>
public sealed partial class RefundExecutionService : BackgroundService
{
    private readonly IRefundExecutionStore _store;
    private readonly IRefundExecutor _executor;
    private readonly IRefundExecutorLease _lease;
    private readonly bool _processLocalWriter;
    private readonly TimeProvider _timeProvider;
    private readonly RefundExecutionOptions _options;
    private readonly ILogger<RefundExecutionService> _logger;

    public RefundExecutionService(
        IRefundExecutionStore store,
        IRefundExecutor executor,
        IEnumerable<IProcessLocalRefundWriter> processLocalWriters,
        IRefundExecutorLease lease,
        TimeProvider timeProvider,
        IOptions<RefundOptions> options,
        ILogger<RefundExecutionService> logger)
    {
        _store = store;
        _executor = executor;
        _lease = lease;
        _processLocalWriter = processLocalWriters.Any();
        _timeProvider = timeProvider;
        _options = options.Value.Execution;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();

        using var timer = new PeriodicTimer(_options.PollInterval, _timeProvider);
        try
        {
            do
            {
                if (!await PollAsync(stoppingToken))
                {
                    // Refund execution stays off in this Gateway until it is restarted.
                    return;
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>One poll; false when refund execution must stop for the rest of the process lifetime.</summary>
    private async Task<bool> PollAsync(CancellationToken stoppingToken)
    {
        if (await HoldLeaseAsync(stoppingToken) is null)
        {
            return true;
        }

        IReadOnlyList<ApprovedRefundKey> due;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(_options.RequestTimeout);
            due = await _store.ListDueAsync(_timeProvider.GetUtcNow(), _options.BatchSize, timeout.Token);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogNotListed(_logger, exception.GetType().FullName);
            return true;
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Failed after shutdown began: the service ends like any other shutdown.
            return true;
        }

        foreach (var key in due)
        {
            stoppingToken.ThrowIfCancellationRequested();
            var fencingToken = await HoldLeaseAsync(stoppingToken);
            if (fencingToken is null)
            {
                return true;
            }

            try
            {
                await _executor.ExecuteAsync(key.Id, key.TenantId, fencingToken, stoppingToken);
            }
            catch (RefundFencedException) when (!stoppingToken.IsCancellationRequested)
            {
                // A newer lease holder has called the marketplace.
                if (_processLocalWriter)
                {
                    // This Gateway must not execute refunds any more.
                    LogFenced(_logger, key.Id, key.TenantId);
                    throw new InvalidOperationException(
                        "The marketplace fenced this Gateway's refund call: a newer refund executor lease holder exists; refund execution stops.");
                }

                // A shared ledger: a fenced call while this Gateway still holds the same unbroken lease hold cannot be a
                // hand-over, so the newer token came from another token source.
                var heldToken = await HoldLeaseAsync(stoppingToken);
                if (stoppingToken.IsCancellationRequested)
                {
                    return true;
                }

                if (heldToken == fencingToken)
                {
                    // Stop refund execution only: no exception, so the host (and the approval API) keeps running.
                    LogFencedWhileHoldingLease(_logger, key.Id, key.TenantId);
                    return false;
                }

                // Another Gateway took the lease: stand by, and ask the lease again on the next poll.
                LogFencedStandby(_logger, key.Id, key.TenantId);
                return true;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // The executor has logged the details; the request stays Approved and a later poll retries it.
                LogFailed(_logger, key.Id, key.TenantId, exception.GetType().FullName);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                // Failed (or fenced) after shutdown began: the service ends like any other shutdown.
                return true;
            }
        }

        return true;
    }

    /// <summary>
    /// The fencing token of this Gateway's hold; null to skip the rest of this poll. When another Gateway holds it, throws
    /// with a process-local writer and returns null (stand by) with a shared one.
    /// </summary>
    private async Task<long?> HoldLeaseAsync(CancellationToken stoppingToken)
    {
        long? token;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(_options.RequestTimeout);
            token = await _lease.TryHoldAsync(timeout.Token);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogLeaseUnavailable(_logger, exception.GetType().FullName);
            return null;
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Failed after shutdown began: the service ends like any other shutdown.
            return null;
        }

        if (token is null)
        {
            if (!_processLocalWriter)
            {
                LogLeaseStandby(_logger);
                return null;
            }

            LogLeaseHeldElsewhere(_logger);
            throw new InvalidOperationException(
                "Another Gateway instance executes refunds against its own in-memory marketplace; refund execution stops.");
        }

        return token;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Approved refund requests could not be listed ({ErrorType}); retrying on the next poll.")]
    private static partial void LogNotListed(ILogger logger, string? errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund request {RequestId} for tenant {TenantId} failed ({ErrorType}); retrying after its backoff.")]
    private static partial void LogFailed(ILogger logger, Guid requestId, string tenantId, string? errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "The refund executor lease could not be checked ({ErrorType}); skipping the rest of this poll.")]
    private static partial void LogLeaseUnavailable(ILogger logger, string? errorType);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Another Gateway instance executes refunds against its own in-memory marketplace; this instance stops executing refunds. Run refund execution in one Gateway only.")]
    private static partial void LogLeaseHeldElsewhere(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Refund request {RequestId} for tenant {TenantId}: the marketplace fenced the call, a newer refund executor lease holder exists; this instance stops executing refunds. It stays Approved.")]
    private static partial void LogFenced(ILogger logger, Guid requestId, string tenantId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Another Gateway holds the refund executor lease; this instance stands by and checks again on the next poll.")]
    private static partial void LogLeaseStandby(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Refund request {RequestId} for tenant {TenantId}: the marketplace fenced the call while this Gateway still holds the refund executor lease: another Gateway takes the lease from a different database, or the fencing-token sequence was reset; this instance stops executing refunds. It stays Approved.")]
    private static partial void LogFencedWhileHoldingLease(ILogger logger, Guid requestId, string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund request {RequestId} for tenant {TenantId}: the marketplace fenced the call, another Gateway took the refund executor lease; this instance stands by. It stays Approved.")]
    private static partial void LogFencedStandby(ILogger logger, Guid requestId, string tenantId);
}
