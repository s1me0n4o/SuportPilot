using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds.Execution;

public interface IRefundExecutionStore
{
    /// <summary>Up to <paramref name="limit"/> Approved requests of every tenant, oldest <c>decided_at</c> first.</summary>
    Task<IReadOnlyList<ApprovedRefundKey>> ListApprovedAsync(int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Executes the tenant's Approved request once, in one transaction that holds a row lock on it while
    /// <paramref name="execute"/> runs: the request's new status and the ticket's answer are written together, or
    /// nothing is. <paramref name="execute"/> is not called when the request is not Approved, does not exist (another
    /// tenant's id included) or is locked by another executor. When it throws (cancellation included), nothing is
    /// written and the exception propagates, so the request stays Approved. A record that is not Executed or Failed,
    /// or whose failure code does not match its status, throws <see cref="ArgumentException"/> and writes nothing.
    /// </summary>
    Task<RefundExecutionStoreResult> ExecuteAsync(
        Guid id,
        string tenantId,
        Func<ApprovedRefund, CancellationToken, Task<RefundExecutionRecord>> execute,
        CancellationToken cancellationToken);
}

/// <summary>Identifies one Approved request.</summary>
public sealed record ApprovedRefundKey(Guid Id, string TenantId);

/// <summary>
/// An Approved request as stored. <see cref="Amount"/> and <see cref="PaymentIds"/> are a snapshot from proposal time:
/// the backend re-checks them against the live records.
/// </summary>
public sealed record ApprovedRefund(
    Guid Id,
    string TenantId,
    Guid TicketId,
    string RequesterId,
    string OrderId,
    IReadOnlyList<string> PaymentIds,
    decimal Amount,
    string Currency);

/// <summary>
/// The outcome to record: <see cref="RefundRequestStatus.Executed"/> without a failure code, or
/// <see cref="RefundRequestStatus.Failed"/> with one; and the answer that replaces the ticket's answer.
/// </summary>
public sealed record RefundExecutionRecord(
    RefundRequestStatus Status,
    string? FailureCode,
    DateTimeOffset ExecutedAt,
    string TicketAnswer)
{
    /// <summary>Throws <see cref="ArgumentException"/> unless the record can be stored.</summary>
    public void Validate()
    {
        var valid = Status switch
        {
            RefundRequestStatus.Executed => FailureCode is null,
            RefundRequestStatus.Failed => FailureCode is not null && RefundFailureCodes.All.Contains(FailureCode),
            _ => false,
        };
        if (!valid)
        {
            throw new ArgumentException(
                "An execution record is Executed without a failure code, or Failed with a known failure code.");
        }

        if (string.IsNullOrWhiteSpace(TicketAnswer))
        {
            throw new ArgumentException("An execution record needs a ticket answer.");
        }
    }
}

/// <summary>The outcome of <see cref="IRefundExecutionStore.ExecuteAsync"/>.</summary>
public abstract record RefundExecutionStoreResult
{
    private RefundExecutionStoreResult()
    {
    }

    /// <summary>The request is now <paramref name="Status"/> (Executed or Failed) and the ticket has its answer.</summary>
    public sealed record Recorded(RefundRequestStatus Status) : RefundExecutionStoreResult;

    /// <summary>The request is <paramref name="Current"/>, not Approved: nothing was executed or changed.</summary>
    public sealed record NotApproved(RefundRequestStatus Current) : RefundExecutionStoreResult;

    /// <summary>No such request for this tenant, or another executor holds it: nothing was executed or changed.</summary>
    public sealed record Skipped : RefundExecutionStoreResult;
}
