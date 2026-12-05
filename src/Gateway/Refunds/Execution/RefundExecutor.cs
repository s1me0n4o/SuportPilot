using Microsoft.Extensions.Options;
using SupportPilot.Marketplace;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds.Execution;

public interface IRefundExecutor
{
    /// <summary>
    /// Claims and executes one Approved refund request once, sending <paramref name="fencingToken"/> (the executor lease's
    /// token, or null without a lease) to the marketplace; see <see cref="RefundExecutor"/>.
    /// </summary>
    Task<RefundExecutionOutcome> ExecuteAsync(Guid id, string tenantId, long? fencingToken, CancellationToken cancellationToken);
}

/// <summary>
/// The outcome of one <see cref="IRefundExecutor.ExecuteAsync"/>: the claim, and the execution when the claim was
/// <see cref="RefundClaimResult.Claimed"/> (null otherwise).
/// </summary>
public sealed record RefundExecutionOutcome(RefundClaimResult Claim, RefundExecutionStoreResult? Execution = null);

/// <summary>
/// Executes one Approved refund request exactly once. It first claims an attempt (counted and committed before the
/// backend call; a request with <see cref="RefundRetryOptions.MaxAttempts"/> attempts is dead-lettered instead). Then,
/// under the store's row lock, it asks the marketplace to refund the stored payments, with the request id as the
/// idempotency key, and records <see cref="RefundRequestStatus.Executed"/> or <see cref="RefundRequestStatus.Failed"/>
/// (with the refusal's code), the backend's result and a fixed ticket answer from <see cref="RefundExecutionAnswers"/>.
/// It sends the approved amount (<see cref="ApprovedRefund.ApprovedAmount"/>), which may be less than the proposed amount;
/// the stored payment ids are only a snapshot: the marketplace re-checks them against the live records. When
/// the backend call throws or the request runs past <see cref="RefundExecutionOptions.RequestTimeout"/>, nothing is
/// recorded, the request stays Approved with its attempt counted and the exception propagates; a later attempt, after
/// the backoff, replays the backend's result through the same key. When the backend fences the call
/// (<see cref="PaymentRefundResult.Fenced"/>: the lease token is older than one it has seen), nothing is recorded either,
/// and <see cref="RefundFencedException"/> propagates: this Gateway no longer holds the lease. The stored kind is sent
/// with the refund (<see cref="RefundRequestKind.Refund"/> as <see cref="PaymentRefundKind.HeldFunds"/>,
/// <see cref="RefundRequestKind.Clawback"/> as <see cref="PaymentRefundKind.Clawback"/>); an undefined kind throws
/// before the backend is called, so nothing is recorded.
/// </summary>
public sealed partial class RefundExecutor : IRefundExecutor
{
    private readonly IRefundExecutionStore _store;
    private readonly IMarketplaceRefundWriter _writer;
    private readonly TimeProvider _timeProvider;
    private readonly RefundExecutionOptions _options;
    private readonly RefundRetryPolicy _policy;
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
        _policy = RefundRetryPolicy.From(_options.RetryPolicy);
        _logger = logger;
    }

    public static string ExecutedAnswer(decimal amount, string currency, string orderId) =>
        RefundExecutionAnswers.Executed(amount, currency, orderId);

    public static string FailedAnswer(string orderId) => RefundExecutionAnswers.Failed(orderId);

    public async Task<RefundExecutionOutcome> ExecuteAsync(Guid id, string tenantId, long? fencingToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        // One timeout covers the claim, the backend call and the commit.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.RequestTimeout);

        string? failureCode = null;
        RefundClaimResult claim;
        RefundExecutionStoreResult? execution = null;
        try
        {
            claim = await _store.ClaimAsync(id, tenantId, _timeProvider.GetUtcNow(), _policy, timeout.Token);
            if (claim is RefundClaimResult.Claimed claimed)
            {
                execution = await _store.ExecuteAsync(id, tenantId, claimed.Attempt, async (refund, token) =>
                {
                    var record = await RefundAsync(refund, fencingToken, token);
                    failureCode = record.FailureCode;
                    return record;
                }, timeout.Token);
            }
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

        switch (claim)
        {
            case RefundClaimResult.Claimed:
                LogExecution(id, tenantId, execution!, failureCode);
                break;
            case RefundClaimResult.DeadLettered deadLettered:
                LogDeadLettered(_logger, id, tenantId, deadLettered.Attempts);
                if (!deadLettered.TicketUpdated)
                {
                    LogTicketNotUpdated(_logger, id, tenantId, deadLettered.TicketId);
                }

                break;
            case RefundClaimResult.NotDue:
                LogNotDue(_logger, id, tenantId);
                break;
            case RefundClaimResult.NotApproved notApproved:
                LogNotApproved(_logger, id, tenantId, notApproved.Current);
                break;
            default:
                LogSkipped(_logger, id, tenantId);
                break;
        }

        return new RefundExecutionOutcome(claim, execution);
    }

    private void LogExecution(Guid id, string tenantId, RefundExecutionStoreResult execution, string? failureCode)
    {
        switch (execution)
        {
            case RefundExecutionStoreResult.Recorded recorded:
                LogRecorded(_logger, id, tenantId, recorded.Status, failureCode ?? "none");
                if (!recorded.TicketUpdated)
                {
                    LogTicketNotUpdated(_logger, id, tenantId, recorded.TicketId);
                }

                break;
            case RefundExecutionStoreResult.NotApproved notApproved:
                LogNotApproved(_logger, id, tenantId, notApproved.Current);
                break;
            default:
                LogSkipped(_logger, id, tenantId);
                break;
        }
    }

    /// <summary>The marketplace kind of a stored kind. An undefined kind throws <see cref="ArgumentOutOfRangeException"/>.</summary>
    private static PaymentRefundKind BackendKind(RefundRequestKind kind) => kind switch
    {
        RefundRequestKind.Refund => PaymentRefundKind.HeldFunds,
        RefundRequestKind.Clawback => PaymentRefundKind.Clawback,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown refund request kind."),
    };

    private async Task<RefundExecutionRecord> RefundAsync(ApprovedRefund refund, long? fencingToken, CancellationToken cancellationToken)
    {
        var kind = BackendKind(refund.Kind);
        // Every field comes from the stored request; the key makes a retry replay the first result.
        var result = await _writer.RefundPaymentsAsync(
            new PaymentRefund(
                refund.TenantId,
                refund.Id.ToString("N"),
                refund.OrderId,
                refund.RequesterId,
                refund.PaymentIds,
                refund.ApprovedAmount,
                refund.Currency,
                fencingToken,
                kind),
            cancellationToken);
        var executedAt = _timeProvider.GetUtcNow();

        return result switch
        {
            PaymentRefundResult.Refunded refunded => new RefundExecutionRecord(
                RefundRequestStatus.Executed,
                refunded.Replayed ? RefundBackendResult.Replayed : RefundBackendResult.Refunded,
                null,
                executedAt,
                RefundExecutionAnswers.Executed(refunded.Amount, refunded.Currency, refund.OrderId)),
            PaymentRefundResult.Refused refused => new RefundExecutionRecord(
                RefundRequestStatus.Failed,
                RefundBackendResult.Refused,
                RefundFailureCodes.For(refused.Reason),
                executedAt,
                RefundExecutionAnswers.ForRefusal(refused.Reason, refund.OrderId)),
            // Not a verdict on the request: throwing rolls back the store's transaction, so nothing is recorded.
            PaymentRefundResult.Fenced => throw new RefundFencedException(),
            _ => throw new InvalidOperationException("The marketplace returned an unknown refund result."),
        };
    }

    // Logs the request id, the tenant, the ticket id, the outcome and the failure code or exception type only: never the
    // reason, the amount, the answer or an exception message.
    [LoggerMessage(Level = LogLevel.Information, Message = "Refund request {RequestId} for tenant {TenantId}: executed, now {Status} (failure code {FailureCode}).")]
    private static partial void LogRecorded(ILogger logger, Guid requestId, string tenantId, RefundRequestStatus status, string failureCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund request {RequestId} for tenant {TenantId}: dead-lettered after {Attempts} attempts without a recorded result; a human must check the backend.")]
    private static partial void LogDeadLettered(ILogger logger, Guid requestId, string tenantId, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund request {RequestId} for tenant {TenantId}: the outcome is recorded but ticket {TicketId} was not updated (no matching ticket row).")]
    private static partial void LogTicketNotUpdated(ILogger logger, Guid requestId, string tenantId, Guid ticketId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refund request {RequestId} for tenant {TenantId}: not executed, it is not due yet (not_due).")]
    private static partial void LogNotDue(ILogger logger, Guid requestId, string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refund request {RequestId} for tenant {TenantId}: not executed, it is {Status} (not_approved).")]
    private static partial void LogNotApproved(ILogger logger, Guid requestId, string tenantId, RefundRequestStatus status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refund request {RequestId} for tenant {TenantId}: not executed (skipped).")]
    private static partial void LogSkipped(ILogger logger, Guid requestId, string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund request {RequestId} for tenant {TenantId}: not executed within {Timeout} (timeout); it stays Approved.")]
    private static partial void LogTimedOut(ILogger logger, Guid requestId, string tenantId, TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refund request {RequestId} for tenant {TenantId}: not executed ({ErrorType}); it stays Approved.")]
    private static partial void LogNotExecuted(ILogger logger, Guid requestId, string tenantId, string? errorType);
}
