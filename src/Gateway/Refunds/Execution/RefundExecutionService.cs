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
/// When an <see cref="IProcessLocalRefundWriter"/> is registered (a refund writer whose idempotency records live in this
/// process only), the service holds the <see cref="IRefundExecutorLease"/> before every list and again before every
/// request, so an instance that lost the lease mid-batch stops before its next backend call. The fencing token from the
/// check just before a request goes with that request to the marketplace, which refuses (fences) a call whose token is
/// older than one it has seen; a fenced Gateway logs Critical and throws, which stops the host, just as when it finds the
/// lease held elsewhere. Without a process-local writer the lease is never asked and the token is null. The registration decides,
/// not the type of the resolved <see cref="IMarketplaceRefundWriter"/>, so a decorator around the writer cannot turn the
/// guard off. When another Gateway holds the lease, the service logs Critical and throws, which stops the host: two
/// processes would each refund once with the same key. When the lease cannot be checked (for example the database is
/// down), the rest of that poll is skipped; requests it did not reach stay Approved without a counted attempt.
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
                await PollAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task PollAsync(CancellationToken stoppingToken)
    {
        if (_processLocalWriter && await HoldLeaseAsync(stoppingToken) is null)
        {
            return;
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
            return;
        }

        foreach (var key in due)
        {
            stoppingToken.ThrowIfCancellationRequested();
            long? fencingToken = null;
            if (_processLocalWriter)
            {
                fencingToken = await HoldLeaseAsync(stoppingToken);
                if (fencingToken is null)
                {
                    return;
                }
            }

            try
            {
                await _executor.ExecuteAsync(key.Id, key.TenantId, fencingToken, stoppingToken);
            }
            catch (RefundFencedException)
            {
                // A newer lease holder has called the marketplace: this Gateway must not execute refunds any more.
                LogFenced(_logger, key.Id, key.TenantId);
                throw new InvalidOperationException(
                    "The marketplace fenced this Gateway's refund call: a newer refund executor lease holder exists; refund execution stops.");
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // The executor has logged the details; the request stays Approved and a later poll retries it.
                LogFailed(_logger, key.Id, key.TenantId, exception.GetType().FullName);
            }
        }
    }

    /// <summary>
    /// The fencing token of this Gateway's hold; null to skip the rest of this poll. Throws when another Gateway holds it.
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

        if (token is null)
        {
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
}
