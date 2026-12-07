using System.Collections.Concurrent;
using SupportPilot.Gateway.Refunds.Execution;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds.Execution;

/// <summary>
/// In-memory <see cref="IRefundExecutionStore"/> that behaves like the PostgreSQL store: due Approved requests are listed
/// never-attempted first, then by last attempt and by the order they were added (like <c>decided_at</c>); a claim counts
/// an attempt and sets the backoff, or dead-letters a request that used up its attempts; a request held by another
/// executor (<see cref="Lock"/>) or of another tenant is skipped; only an Approved request with the claimed attempt
/// reaches the callback, and nothing is written unless the callback returns and the commit succeeds.
/// <see cref="FailNextCommit"/> makes the next commit throw after the callback ran, like a crash between the backend
/// call and the commit. <see cref="MissingTickets"/> makes ticket updates change no row. Each execution row carries the
/// approved amount, like <c>refund_executions.amount</c>.
/// </summary>
internal sealed class FakeRefundExecutionStore : IRefundExecutionStore
{
    public const string CommitFailureDetail = "commit-failed-secret-detail";

    private readonly Dictionary<Guid, Entry> _requests = new();
    private readonly ConcurrentDictionary<Guid, bool> _locked = new();
    private readonly Lock _lock = new();

    public bool FailNextCommit { get; set; }

    /// <summary>Ticket ids with no ticket row: updating them changes nothing.</summary>
    public ConcurrentDictionary<Guid, bool> MissingTickets { get; } = new();

    /// <summary>Thrown by the next <see cref="ListDueAsync"/> calls, one per call, before it returns.</summary>
    public ConcurrentQueue<Exception> ListFailures { get; } = new();

    public ConcurrentQueue<int> ListCalls { get; } = new();

    /// <summary>When set, each <see cref="ListDueAsync"/> call adds "list", so a test can order it among other fakes' calls.</summary>
    public ConcurrentQueue<string>? Events { get; set; }

    /// <summary>
    /// When set, each <see cref="ListDueAsync"/> call waits until its token is cancelled and then throws this exception,
    /// like a backend call that fails late, after shutdown began.
    /// </summary>
    public Exception? HangThenThrow { get; set; }

    public ConcurrentQueue<(Guid Id, string TenantId)> ClaimCalls { get; } = new();

    public ConcurrentQueue<(Guid Id, string TenantId)> ExecuteCalls { get; } = new();

    /// <summary>The committed records, like the updated <c>refund_requests</c> rows.</summary>
    public ConcurrentQueue<(Guid Id, RefundExecutionRecord Record)> Records { get; } = new();

    /// <summary>The committed <c>refund_executions</c> rows.</summary>
    public ConcurrentQueue<ExecutionRow> Executions { get; } = new();

    /// <summary>The committed ticket answers by ticket id, like the updated <c>tickets</c> rows.</summary>
    public ConcurrentDictionary<Guid, (string Answer, DateTimeOffset AnsweredAt)> TicketAnswers { get; } = new();

    public FakeRefundExecutionStore Add(
        ApprovedRefund refund,
        RefundRequestStatus status = RefundRequestStatus.Approved,
        int attemptCount = 0,
        DateTimeOffset? lastAttemptAt = null,
        DateTimeOffset? nextAttemptAt = null)
    {
        lock (_lock)
        {
            _requests[refund.Id] = new Entry(refund, _requests.Count)
            {
                Status = status,
                AttemptCount = attemptCount,
                LastAttemptAt = lastAttemptAt,
                NextAttemptAt = nextAttemptAt,
            };
        }

        return this;
    }

    public FakeRefundExecutionStore Lock(Guid id)
    {
        _locked[id] = true;
        return this;
    }

    public RefundRequestStatus StatusOf(Guid id)
    {
        lock (_lock)
        {
            return _requests[id].Status;
        }
    }

    public (int AttemptCount, DateTimeOffset? LastAttemptAt, DateTimeOffset? NextAttemptAt) AttemptsOf(Guid id)
    {
        lock (_lock)
        {
            var entry = _requests[id];
            return (entry.AttemptCount, entry.LastAttemptAt, entry.NextAttemptAt);
        }
    }

    public async Task<IReadOnlyList<ApprovedRefundKey>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        ListCalls.Enqueue(limit);
        Events?.Enqueue("list");
        if (HangThenThrow is { } late)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw late;
            }
        }

        if (ListFailures.TryDequeue(out var failure))
        {
            throw failure;
        }

        lock (_lock)
        {
            IReadOnlyList<ApprovedRefundKey> keys = _requests.Values
                .Where(entry => entry.Status == RefundRequestStatus.Approved && (entry.NextAttemptAt is null || entry.NextAttemptAt <= now))
                .OrderBy(entry => entry.LastAttemptAt is not null)
                .ThenBy(entry => entry.LastAttemptAt)
                .ThenBy(entry => entry.Added)
                .ThenBy(entry => entry.Refund.Id)
                .Select(entry => new ApprovedRefundKey(entry.Refund.Id, entry.Refund.TenantId))
                .Take(limit)
                .ToArray();
            return keys;
        }
    }

    public Task<RefundClaimResult> ClaimAsync(
        Guid id,
        string tenantId,
        DateTimeOffset now,
        RefundRetryPolicy policy,
        CancellationToken cancellationToken)
    {
        ClaimCalls.Enqueue((id, tenantId));
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lock)
        {
            if (!_requests.TryGetValue(id, out var entry) || entry.Refund.TenantId != tenantId || _locked.ContainsKey(id))
            {
                return Task.FromResult<RefundClaimResult>(new RefundClaimResult.Skipped());
            }

            if (entry.Status != RefundRequestStatus.Approved)
            {
                return Task.FromResult<RefundClaimResult>(new RefundClaimResult.NotApproved(entry.Status));
            }

            if (entry.NextAttemptAt > now)
            {
                return Task.FromResult<RefundClaimResult>(new RefundClaimResult.NotDue());
            }

            if (entry.AttemptCount >= policy.MaxAttempts)
            {
                entry.Status = RefundRequestStatus.DeadLettered;
                var updated = UpdateTicket(entry.Refund.TicketId, RefundExecutionAnswers.DeadLettered, now);
                Executions.Enqueue(new ExecutionRow(
                    id, tenantId, entry.AttemptCount, now, RefundRequestStatus.DeadLettered, null, null, entry.Refund.ApprovedAmount, entry.Refund.Currency));
                return Task.FromResult<RefundClaimResult>(new RefundClaimResult.DeadLettered(entry.Refund.TicketId, updated, entry.AttemptCount));
            }

            entry.AttemptCount++;
            entry.LastAttemptAt = now;
            entry.NextAttemptAt = policy.NextAttemptAt(now, entry.AttemptCount);
            return Task.FromResult<RefundClaimResult>(new RefundClaimResult.Claimed(entry.AttemptCount));
        }
    }

    public async Task<RefundExecutionStoreResult> ExecuteAsync(
        Guid id,
        string tenantId,
        int attempt,
        Func<ApprovedRefund, CancellationToken, Task<RefundExecutionRecord>> execute,
        CancellationToken cancellationToken)
    {
        ExecuteCalls.Enqueue((id, tenantId));
        cancellationToken.ThrowIfCancellationRequested();

        Entry? entry;
        lock (_lock)
        {
            if (!_requests.TryGetValue(id, out entry) || entry.Refund.TenantId != tenantId || _locked.ContainsKey(id))
            {
                return new RefundExecutionStoreResult.Skipped();
            }

            if (entry.Status != RefundRequestStatus.Approved)
            {
                return new RefundExecutionStoreResult.NotApproved(entry.Status);
            }

            if (entry.AttemptCount != attempt)
            {
                return new RefundExecutionStoreResult.Skipped();
            }

            // Holding the "row lock" while the callback runs: a concurrent claim or execution is skipped.
            _locked[id] = true;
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
                entry.Status = record.Status;
                Records.Enqueue((id, record));
                var updated = UpdateTicket(entry.Refund.TicketId, record.TicketAnswer, record.ExecutedAt);
                Executions.Enqueue(new ExecutionRow(
                    id, tenantId, attempt, record.ExecutedAt, record.Status, RefundBackendResultText.For(record.BackendResult),
                    record.FailureCode, entry.Refund.ApprovedAmount, entry.Refund.Currency));
                return new RefundExecutionStoreResult.Recorded(record.Status, entry.Refund.TicketId, updated);
            }
        }
        finally
        {
            _locked.TryRemove(id, out _);
        }
    }

    private bool UpdateTicket(Guid ticketId, string answer, DateTimeOffset answeredAt)
    {
        if (MissingTickets.ContainsKey(ticketId))
        {
            return false;
        }

        TicketAnswers[ticketId] = (answer, answeredAt);
        return true;
    }

    /// <summary>One <c>refund_executions</c> row; the actor is always <c>executor</c>.</summary>
    public sealed record ExecutionRow(
        Guid RefundRequestId,
        string TenantId,
        int Attempt,
        DateTimeOffset RecordedAt,
        RefundRequestStatus Outcome,
        string? BackendResult,
        string? FailureCode,
        decimal Amount,
        string Currency);

    private sealed class Entry(ApprovedRefund refund, int added)
    {
        public ApprovedRefund Refund { get; } = refund;

        public int Added { get; } = added;

        public RefundRequestStatus Status { get; set; }

        public int AttemptCount { get; set; }

        public DateTimeOffset? LastAttemptAt { get; set; }

        public DateTimeOffset? NextAttemptAt { get; set; }
    }
}
