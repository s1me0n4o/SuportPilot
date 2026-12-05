using System.Collections.Concurrent;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// In-memory <see cref="IRefundRequestStore"/> over a fixed set of requests per tenant. It records calls, applies the
/// real <see cref="RefundDecisionRules"/> under a lock with <see cref="Policy"/> (when unset: one approval, two for a
/// clawback), keeps the applied decisions like the audit table, and can throw or wait until cancelled.
/// </summary>
internal sealed class FakeRefundRequestStore : IRefundRequestStore
{
    private readonly ConcurrentDictionary<Guid, (string TenantId, RefundRequestView Request)> _requests = new();
    private readonly Lock _lock = new();

    public Exception? ExceptionToThrow { get; init; }

    public bool WaitUntilCancelled { get; init; }

    public bool ObservedCancellation { get; private set; }

    /// <summary>The app's policy; set by the test after the host starts so the fake uses the configured thresholds.</summary>
    public RefundApprovalPolicy? Policy { get; set; }

    public ConcurrentQueue<(string TenantId, int Limit)> ListCalls { get; } = new();

    public ConcurrentQueue<RefundDecisionCommand> DecideCalls { get; } = new();

    /// <summary>One entry per applied decision, like a <c>refund_decisions</c> row.</summary>
    public ConcurrentQueue<(RefundDecisionCommand Command, RefundRequestStatus ResultingStatus)> Decisions { get; } = new();

    public FakeRefundRequestStore Add(string tenantId, RefundRequestView request)
    {
        _requests[request.Id] = (tenantId, request);
        return this;
    }

    public RefundRequestView Get(Guid id) => _requests[id].Request;

    public async Task<IReadOnlyList<RefundRequestView>> ListPendingAsync(string tenantId, int limit, CancellationToken cancellationToken)
    {
        ListCalls.Enqueue((tenantId, limit));
        await FailIfConfiguredAsync(cancellationToken);

        return _requests.Values
            .Where(entry => entry.TenantId == tenantId && entry.Request.Status == RefundRequestStatus.Pending)
            .Select(entry => entry.Request)
            .OrderBy(request => request.CreatedAt)
            .Take(limit)
            .ToArray();
    }

    public async Task<RefundDecisionResult> DecideAsync(RefundDecisionCommand command, CancellationToken cancellationToken)
    {
        DecideCalls.Enqueue(command);
        await FailIfConfiguredAsync(cancellationToken);

        lock (_lock)
        {
            if (!_requests.TryGetValue(command.Id, out var entry) || entry.TenantId != command.TenantId)
            {
                return new RefundDecisionResult.NotFound();
            }

            var current = entry.Request;
            var required = Policy?.RequiredApprovals(command.TenantId, current.Currency, current.Amount, current.Kind)
                ?? (current.Kind == RefundRequestKind.Clawback ? 2 : 1);
            var outcome = RefundDecisionRules.Decide(current.Status, current.ApprovedBy, required, command.Action, command.Approver);

            RefundRequestView decided;
            switch (outcome)
            {
                case RefundDecisionOutcome.AlreadyDecided:
                    return new RefundDecisionResult.AlreadyDecided(current.Status);
                case RefundDecisionOutcome.SameApprover:
                    return new RefundDecisionResult.SameApprover();
                case RefundDecisionOutcome.AwaitingSecondApproval:
                    decided = current with { ApprovedBy = [.. current.ApprovedBy, command.Approver] };
                    break;
                case RefundDecisionOutcome.Approved:
                    decided = current with
                    {
                        Status = RefundRequestStatus.Approved,
                        DecidedAt = command.DecidedAt,
                        DecidedBy = command.Approver,
                        ApprovedBy = [.. current.ApprovedBy, command.Approver],
                    };
                    break;
                default:
                    decided = current with { Status = RefundRequestStatus.Rejected, DecidedAt = command.DecidedAt, DecidedBy = command.Approver };
                    break;
            }

            _requests[command.Id] = (command.TenantId, decided);
            Decisions.Enqueue((command, decided.Status));
            return new RefundDecisionResult.Decided(decided);
        }
    }

    private async Task FailIfConfiguredAsync(CancellationToken cancellationToken)
    {
        if (WaitUntilCancelled)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                ObservedCancellation = cancellationToken.IsCancellationRequested;
                throw;
            }
        }

        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }
    }
}
