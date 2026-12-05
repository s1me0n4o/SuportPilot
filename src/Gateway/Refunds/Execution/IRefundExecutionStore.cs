using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds.Execution;

public interface IRefundExecutionStore
{
    /// <summary>
    /// Up to <paramref name="limit"/> Approved requests of every tenant that are due at <paramref name="now"/> (no
    /// <c>next_attempt_at</c>, or one at or before <paramref name="now"/>): never-attempted first, then the least recently
    /// attempted, then the oldest <c>decided_at</c> and the id.
    /// </summary>
    Task<IReadOnlyList<ApprovedRefundKey>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Claims one attempt at the tenant's Approved request in one short transaction that row-locks it, and commits before
    /// any backend call, so a crash or a timeout also counts. A request that already had
    /// <see cref="RefundRetryPolicy.MaxAttempts"/> attempts is dead-lettered instead, in the same transaction: its status,
    /// the ticket's answer and one <c>refund_executions</c> row are written together. A missing request, another
    /// tenant's, or one another executor holds is <see cref="RefundClaimResult.Skipped"/>; nothing changes then, nor for
    /// <see cref="RefundClaimResult.NotApproved"/> and <see cref="RefundClaimResult.NotDue"/>.
    /// </summary>
    Task<RefundClaimResult> ClaimAsync(
        Guid id,
        string tenantId,
        DateTimeOffset now,
        RefundRetryPolicy policy,
        CancellationToken cancellationToken);

    /// <summary>
    /// Executes the tenant's Approved request once, for the claimed <paramref name="attempt"/>, in one transaction that
    /// holds a row lock on it while <paramref name="execute"/> runs: the request's new status, the ticket's answer and one
    /// <c>refund_executions</c> row are written together, or nothing is. <paramref name="execute"/> is not called when the
    /// request is not Approved, does not exist (another tenant's id included), is locked by another executor, or was
    /// claimed again since (its attempt count is no longer <paramref name="attempt"/>). When it throws (cancellation
    /// included), nothing is written and the exception propagates, so the request stays Approved with its attempt
    /// counted. A record that does not validate throws <see cref="ArgumentException"/> and writes nothing.
    /// </summary>
    Task<RefundExecutionStoreResult> ExecuteAsync(
        Guid id,
        string tenantId,
        int attempt,
        Func<ApprovedRefund, CancellationToken, Task<RefundExecutionRecord>> execute,
        CancellationToken cancellationToken);
}

/// <summary>Identifies one Approved request.</summary>
public sealed record ApprovedRefundKey(Guid Id, string TenantId);

/// <summary>
/// An Approved request as stored. <see cref="Amount"/> (the proposed amount) and <see cref="PaymentIds"/> are a snapshot
/// from proposal time: the backend re-checks them against the live records. <see cref="ApprovedAmount"/> is what the
/// approvers approved (at most <see cref="Amount"/>): it is what the executor refunds and what the execution audit row
/// records. <see cref="Kind"/> is sent to the backend, which checks the rules of that kind again.
/// </summary>
public sealed record ApprovedRefund(
    Guid Id,
    string TenantId,
    Guid TicketId,
    string RequesterId,
    string OrderId,
    IReadOnlyList<string> PaymentIds,
    decimal Amount,
    string Currency,
    RefundRequestKind Kind,
    decimal ApprovedAmount);

/// <summary>What the marketplace answered, stored in <c>refund_executions.backend_result</c> in snake_case.</summary>
public enum RefundBackendResult
{
    /// <summary>The payments were refunded now.</summary>
    Refunded,

    /// <summary>An earlier call with the same idempotency key had refunded them; nothing changed now.</summary>
    Replayed,

    /// <summary>The backend refused the refund and changed nothing.</summary>
    Refused,
}

public static class RefundBackendResultText
{
    /// <summary>The stored text of <paramref name="result"/>. An undefined value throws <see cref="ArgumentOutOfRangeException"/>.</summary>
    public static string For(RefundBackendResult result) => result switch
    {
        RefundBackendResult.Refunded => "refunded",
        RefundBackendResult.Replayed => "replayed",
        RefundBackendResult.Refused => "refused",
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, "Unknown backend result."),
    };
}

/// <summary>
/// The outcome to record: <see cref="RefundRequestStatus.Executed"/> with a <see cref="RefundBackendResult.Refunded"/>
/// or <see cref="RefundBackendResult.Replayed"/> result and no failure code, or <see cref="RefundRequestStatus.Failed"/>
/// with a <see cref="RefundBackendResult.Refused"/> result and a failure code; and the answer that replaces the ticket's
/// answer.
/// </summary>
public sealed record RefundExecutionRecord(
    RefundRequestStatus Status,
    RefundBackendResult BackendResult,
    string? FailureCode,
    DateTimeOffset ExecutedAt,
    string TicketAnswer)
{
    /// <summary>Throws <see cref="ArgumentException"/> unless the record can be stored.</summary>
    public void Validate()
    {
        var valid = Status switch
        {
            RefundRequestStatus.Executed => BackendResult is RefundBackendResult.Refunded or RefundBackendResult.Replayed
                && FailureCode is null,
            RefundRequestStatus.Failed => BackendResult == RefundBackendResult.Refused
                && FailureCode is not null && RefundFailureCodes.All.Contains(FailureCode),
            _ => false,
        };
        if (!valid)
        {
            throw new ArgumentException(
                "An execution record is Executed (refunded or replayed) without a failure code, or Failed (refused) with a known failure code.");
        }

        if (string.IsNullOrWhiteSpace(TicketAnswer))
        {
            throw new ArgumentException("An execution record needs a ticket answer.");
        }
    }
}

/// <summary>The outcome of <see cref="IRefundExecutionStore.ClaimAsync"/>.</summary>
public abstract record RefundClaimResult
{
    private RefundClaimResult()
    {
    }

    /// <summary>Attempt <paramref name="Attempt"/> is counted and committed: execute it now.</summary>
    public sealed record Claimed(int Attempt) : RefundClaimResult;

    /// <summary>
    /// The request had <paramref name="Attempts"/> attempts, at least <see cref="RefundRetryPolicy.MaxAttempts"/>: it is
    /// now DeadLettered with its <c>refund_executions</c> row, and ticket <paramref name="TicketId"/> has the dead-letter
    /// answer when <paramref name="TicketUpdated"/> (false when no ticket row matched).
    /// </summary>
    public sealed record DeadLettered(Guid TicketId, bool TicketUpdated, int Attempts) : RefundClaimResult;

    /// <summary>The request is Approved but not due before its <c>next_attempt_at</c>: nothing changed.</summary>
    public sealed record NotDue : RefundClaimResult;

    /// <summary>The request is <paramref name="Current"/>, not Approved: nothing changed.</summary>
    public sealed record NotApproved(RefundRequestStatus Current) : RefundClaimResult;

    /// <summary>No such request for this tenant, or another executor holds it: nothing changed.</summary>
    public sealed record Skipped : RefundClaimResult;
}

/// <summary>The outcome of <see cref="IRefundExecutionStore.ExecuteAsync"/>.</summary>
public abstract record RefundExecutionStoreResult
{
    private RefundExecutionStoreResult()
    {
    }

    /// <summary>
    /// The request is now <paramref name="Status"/> (Executed or Failed), with its <c>refund_executions</c> row, and
    /// ticket <paramref name="TicketId"/> has its answer when <paramref name="TicketUpdated"/> (false when no ticket row
    /// matched).
    /// </summary>
    public sealed record Recorded(RefundRequestStatus Status, Guid TicketId, bool TicketUpdated) : RefundExecutionStoreResult;

    /// <summary>The request is <paramref name="Current"/>, not Approved: nothing was executed or changed.</summary>
    public sealed record NotApproved(RefundRequestStatus Current) : RefundExecutionStoreResult;

    /// <summary>
    /// No such request for this tenant, another executor holds it, or it was claimed again since: nothing was executed
    /// or changed.
    /// </summary>
    public sealed record Skipped : RefundExecutionStoreResult;
}
