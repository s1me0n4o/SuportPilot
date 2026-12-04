using System.Collections.Concurrent;
using SupportPilot.Gateway.Refunds.Execution;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds.Execution;

/// <summary>
/// In-memory <see cref="IRefundExecutionStore"/> that behaves like the PostgreSQL store: a request held by another
/// executor (<see cref="Lock"/>) or of another tenant is skipped, only an Approved request reaches the callback, and
/// nothing is written unless the callback returns and the commit succeeds. <see cref="FailNextCommit"/> makes the
/// next commit throw after the callback ran, like a crash between the backend call and the commit.
/// </summary>
internal sealed class FakeRefundExecutionStore : IRefundExecutionStore
{
    public const string CommitFailureDetail = "commit-failed-secret-detail";

    private readonly ConcurrentDictionary<Guid, (ApprovedRefund Refund, RefundRequestStatus Status)> _requests = new();
    private readonly ConcurrentDictionary<Guid, bool> _locked = new();
    private readonly ConcurrentQueue<Guid> _order = new();
    private readonly Lock _lock = new();

    public bool FailNextCommit { get; set; }

    /// <summary>Thrown by the next <see cref="ListApprovedAsync"/> calls, one per call, before it returns.</summary>
    public ConcurrentQueue<Exception> ListFailures { get; } = new();

    public ConcurrentQueue<int> ListCalls { get; } = new();

    public ConcurrentQueue<(Guid Id, string TenantId)> ExecuteCalls { get; } = new();

    /// <summary>The committed records, like the updated <c>refund_requests</c> rows.</summary>
    public ConcurrentQueue<(Guid Id, RefundExecutionRecord Record)> Records { get; } = new();

    /// <summary>The committed ticket answers by ticket id, like the updated <c>tickets</c> rows.</summary>
    public ConcurrentDictionary<Guid, (string Answer, DateTimeOffset AnsweredAt)> TicketAnswers { get; } = new();

    public FakeRefundExecutionStore Add(ApprovedRefund refund, RefundRequestStatus status = RefundRequestStatus.Approved)
    {
        _requests[refund.Id] = (refund, status);
        _order.Enqueue(refund.Id);
        return this;
    }

    public FakeRefundExecutionStore Lock(Guid id)
    {
        _locked[id] = true;
        return this;
    }

    public RefundRequestStatus StatusOf(Guid id) => _requests[id].Status;

    public Task<IReadOnlyList<ApprovedRefundKey>> ListApprovedAsync(int limit, CancellationToken cancellationToken)
    {
        ListCalls.Enqueue(limit);
        if (ListFailures.TryDequeue(out var failure))
        {
            throw failure;
        }

        // In the order the requests were added, like oldest decided_at first.
        IReadOnlyList<ApprovedRefundKey> keys = _order
            .Select(id => _requests[id])
            .Where(entry => entry.Status == RefundRequestStatus.Approved)
            .Select(entry => new ApprovedRefundKey(entry.Refund.Id, entry.Refund.TenantId))
            .Take(limit)
            .ToArray();
        return Task.FromResult(keys);
    }

    public async Task<RefundExecutionStoreResult> ExecuteAsync(
        Guid id,
        string tenantId,
        Func<ApprovedRefund, CancellationToken, Task<RefundExecutionRecord>> execute,
        CancellationToken cancellationToken)
    {
        ExecuteCalls.Enqueue((id, tenantId));
        cancellationToken.ThrowIfCancellationRequested();

        if (!_requests.TryGetValue(id, out var entry) || entry.Refund.TenantId != tenantId || _locked.ContainsKey(id))
        {
            return new RefundExecutionStoreResult.Skipped();
        }

        if (entry.Status != RefundRequestStatus.Approved)
        {
            return new RefundExecutionStoreResult.NotApproved(entry.Status);
        }

        // Holding the "row lock" while the callback runs: a concurrent call is skipped.
        if (!_locked.TryAdd(id, true))
        {
            return new RefundExecutionStoreResult.Skipped();
        }

        try
        {
            var record = await execute(entry.Refund, cancellationToken);
            record.Validate();
            if (FailNextCommit)
            {
                FailNextCommit = false;
                throw new InvalidOperationException(CommitFailureDetail);
            }

            lock (_lock)
            {
                _requests[id] = (entry.Refund, record.Status);
                Records.Enqueue((id, record));
                TicketAnswers[entry.Refund.TicketId] = (record.TicketAnswer, record.ExecutedAt);
            }

            return new RefundExecutionStoreResult.Recorded(record.Status);
        }
        finally
        {
            _locked.TryRemove(id, out _);
        }
    }
}
