using System.Globalization;
using Microsoft.Extensions.Options;
using SupportPilot.Marketplace;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds.Execution;

public interface IRefundExecutor
{
    /// <summary>Executes one Approved refund request once; see <see cref="RefundExecutor"/>.</summary>
    Task<RefundExecutionStoreResult> ExecuteAsync(Guid id, string tenantId, CancellationToken cancellationToken);
}

/// <summary>
/// Executes one Approved refund request exactly once. Under the store's row lock it asks the marketplace to refund the
/// stored payments, with the request id as the idempotency key, and records <see cref="RefundRequestStatus.Executed"/>
/// or <see cref="RefundRequestStatus.Failed"/> (with the refusal's code) and a fixed ticket answer. The stored amount
/// and payment ids are only a snapshot: the marketplace re-checks them against the live records. When the backend call
/// throws or the request runs past <see cref="RefundExecutionOptions.RequestTimeout"/>, nothing is recorded, the request
/// stays Approved and the exception propagates; a later run replays the backend's result through the same key.
/// </summary>
public sealed partial class RefundExecutor : IRefundExecutor
{
    private readonly IRefundExecutionStore _store;
    private readonly IMarketplaceRefundWriter _writer;
    private readonly TimeProvider _timeProvider;
    private readonly RefundExecutionOptions _options;
    private readonly ILogger<RefundExecutor> _logger;

    public RefundExecutor(
        IRefundExecutionStore store,
        IMarketplaceRefundWriter writer,
        TimeProvider timeProvider,
        IOptions<RefundOptions> options,
        ILogger<RefundExecutor> logger)
    {
        _store = store;
        _writer = writer;
        _timeProvider = timeProvider;
        _options = options.Value.Execution;
        _logger = logger;
    }

    public static string ExecutedAnswer(decimal amount, string currency, string orderId) => string.Create(
        CultureInfo.InvariantCulture, $"Your refund of {amount:0.00} {currency} for order {orderId} has been issued.");

    public static string FailedAnswer(string orderId) =>
        $"Your refund for order {orderId} could not be issued. A human support agent will follow up.";

    public async Task<RefundExecutionStoreResult> ExecuteAsync(Guid id, string tenantId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.RequestTimeout);

        string? failureCode = null;
        RefundExecutionStoreResult result;
        try
        {
            result = await _store.ExecuteAsync(id, tenantId, async (refund, token) =>
            {
                var record = await RefundAsync(refund, token);
                failureCode = record.FailureCode;
                return record;
            }, timeout.Token);
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogTimedOut(_logger, id, tenantId, _options.RequestTimeout);
            throw new TimeoutException("The refund request was not executed within the request timeout.", exception);
        }
        catch (Exception exception)
        {
            LogNotExecuted(_logger, id, tenantId, exception.GetType().FullName);
            throw;
        }

        switch (result)
        {
            case RefundExecutionStoreResult.Recorded recorded:
                LogRecorded(_logger, id, tenantId, recorded.Status, failureCode ?? "none");
                break;
            case RefundExecutionStoreResult.NotApproved notApproved:
                LogNotApproved(_logger, id, tenantId, notApproved.Current);
                break;
            default:
                LogSkipped(_logger, id, tenantId);
                break;
        }

        return result;
    }

    private async Task<RefundExecutionRecord> RefundAsync(ApprovedRefund refund, CancellationToken cancellationToken)
    {
        // Every field comes from the stored request; the key makes a retry replay the first result.
        var result = await _writer.RefundPaymentsAsync(
            new PaymentRefund(
                refund.TenantId,
                refund.Id.ToString("N"),
                refund.OrderId,
                refund.RequesterId,
                refund.PaymentIds,
                refund.Amount,
                refund.Currency),
            cancellationToken);
        var executedAt = _timeProvider.GetUtcNow();

        return result switch
        {
            PaymentRefundResult.Refunded refunded => new RefundExecutionRecord(
                RefundRequestStatus.Executed, null, executedAt, ExecutedAnswer(refunded.Amount, refunded.Currency, refund.OrderId)),
            PaymentRefundResult.Refused refused => new RefundExecutionRecord(
                RefundRequestStatus.Failed, RefundFailureCodes.For(refused.Reason), executedAt, FailedAnswer(refund.OrderId)),
            _ => throw new InvalidOperationException("The marketplace returned an unknown refund result."),
        };
    }

    // Logs the request id, the tenant, the outcome and the failure code or exception type only: never the reason, the
    // amount or an exception message.
    [LoggerMessage(Level = LogLevel.Information, Message = "Refund request {RequestId} for tenant {TenantId}: executed, now {Status} (failure code {FailureCode}).")]
    private static partial void LogRecorded(ILogger logger, Guid requestId, string tenantId, RefundRequestStatus status, string failureCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refund request {RequestId} for tenant {TenantId}: not executed, it is {Status} (not_approved).")]
    private static partial void LogNotApproved(ILogger logger, Guid requestId, string tenantId, RefundRequestStatus status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refund request {RequestId} for tenant {TenantId}: not executed (skipped).")]
    private static partial void LogSkipped(ILogger logger, Guid requestId, string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund request {RequestId} for tenant {TenantId}: not executed within {Timeout} (timeout); it stays Approved.")]
    private static partial void LogTimedOut(ILogger logger, Guid requestId, string tenantId, TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refund request {RequestId} for tenant {TenantId}: not executed ({ErrorType}); it stays Approved.")]
    private static partial void LogNotExecuted(ILogger logger, Guid requestId, string tenantId, string? errorType);
}
