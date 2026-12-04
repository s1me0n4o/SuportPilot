using Microsoft.Extensions.Options;

namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// Every <see cref="RefundExecutionOptions.PollInterval"/>, lists up to <see cref="RefundExecutionOptions.BatchSize"/>
/// Approved refund requests and executes them one at a time. A request that fails (an exception or a timeout) is
/// logged and the batch goes on; it stays Approved, so a later poll retries it. A failed list call is logged and the
/// next poll still runs. Registered only when <see cref="RefundExecutionOptions.Enabled"/> is set.
/// </summary>
public sealed partial class RefundExecutionService : BackgroundService
{
    private readonly IRefundExecutionStore _store;
    private readonly IRefundExecutor _executor;
    private readonly TimeProvider _timeProvider;
    private readonly RefundExecutionOptions _options;
    private readonly ILogger<RefundExecutionService> _logger;

    public RefundExecutionService(
        IRefundExecutionStore store,
        IRefundExecutor executor,
        TimeProvider timeProvider,
        IOptions<RefundOptions> options,
        ILogger<RefundExecutionService> logger)
    {
        _store = store;
        _executor = executor;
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
        IReadOnlyList<ApprovedRefundKey> approved;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(_options.RequestTimeout);
            approved = await _store.ListApprovedAsync(_options.BatchSize, timeout.Token);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogNotListed(_logger, exception.GetType().FullName);
            return;
        }

        foreach (var key in approved)
        {
            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                await _executor.ExecuteAsync(key.Id, key.TenantId, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // The executor has logged the details; the request stays Approved and the next poll retries it.
                LogFailed(_logger, key.Id, key.TenantId, exception.GetType().FullName);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Approved refund requests could not be listed ({ErrorType}); retrying on the next poll.")]
    private static partial void LogNotListed(ILogger logger, string? errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund request {RequestId} for tenant {TenantId} failed ({ErrorType}); retrying on the next poll.")]
    private static partial void LogFailed(ILogger logger, Guid requestId, string tenantId, string? errorType);
}
