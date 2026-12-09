using System.Collections.Concurrent;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// In-memory <see cref="IRefundRequestStore"/> over a fixed set of requests per tenant. It records calls, applies the
/// real <see cref="RefundDecisionRules"/> under a lock with <see cref="Policy"/> (when unset: one approval, two for a
/// clawback), keeps the applied decisions like the audit table, and can throw or wait until cancelled. Like the Postgres
/// store, it throws <see cref="ArgumentException"/> for an invalid amount, takes the first approval's amount from
/// <see cref="RefundRequestView.ApprovedAmount"/> (a request with approvals but no amount approved the full amount),
/// fills in the order amounts from its other requests of the same tenant, order and currency (Executed and
/// DeadLettered: executed, Approved: reserved, each by <see cref="RefundRequestView.ApprovedAmount"/> or else its amount), computes the required
/// approvals from the order's total, and reads the remaining amount of a Pending request it approves from
/// <see cref="Balances"/> (when unset: the whole proposed amount remains) less the reserved amount, throwing when the
/// balance is unknown.
/// </summary>
internal sealed class FakeRefundRequestStore : IRefundRequestStore
{
    private readonly ConcurrentDictionary<Guid, (string TenantId, RefundRequestView Request)> _requests = new();
    private readonly ConcurrentDictionary<Guid, RefundTicketView> _tickets = new();
    private readonly Lock _lock = new();

    public Exception? ExceptionToThrow { get; init; }

    public bool WaitUntilCancelled { get; init; }

    public bool ObservedCancellation { get; private set; }

    /// <summary>The app's policy; set by the test after the host starts so the fake uses the configured thresholds.</summary>
    public RefundApprovalPolicy? Policy { get; set; }

    /// <summary>The app's balance reader; set by the test after the host starts, like <see cref="Policy"/>.</summary>
    public IRefundBalanceReader? Balances { get; set; }

    public ConcurrentQueue<(string TenantId, int Limit)> ListCalls { get; } = new();

    public ConcurrentQueue<RefundDecisionCommand> DecideCalls { get; } = new();

    public ConcurrentQueue<(Guid RequestId, string TenantId)> TicketCalls { get; } = new();

    /// <summary>One entry per applied decision, like a <c>refund_decisions</c> row.</summary>
    public ConcurrentQueue<(RefundDecisionCommand Command, RefundRequestStatus ResultingStatus)> Decisions { get; } = new();

    public FakeRefundRequestStore Add(string tenantId, RefundRequestView request)
    {
        _requests[request.Id] = (tenantId, request);
        return this;
    }

    /// <summary>Sets the ticket behind <paramref name="requestId"/>; a request without one has no readable ticket.</summary>
    public FakeRefundRequestStore AddTicket(Guid requestId, RefundTicketView ticket)
    {
        _tickets[requestId] = ticket;
        return this;
    }

    public RefundRequestView Get(Guid id) => _requests[id].Request;

    public async Task<RefundTicketView?> GetTicketAsync(Guid requestId, string tenantId, CancellationToken cancellationToken)
    {
        TicketCalls.Enqueue((requestId, tenantId));
        await FailIfConfiguredAsync(cancellationToken);

        return _requests.TryGetValue(requestId, out var entry) && entry.TenantId == tenantId
            && _tickets.TryGetValue(requestId, out var ticket)
            ? ticket
            : null;
    }

    public async Task<IReadOnlyList<RefundRequestView>> ListPendingAsync(string tenantId, int limit, CancellationToken cancellationToken)
    {
        ListCalls.Enqueue((tenantId, limit));
        await FailIfConfiguredAsync(cancellationToken);

        return _requests.Values
            .Where(entry => entry.TenantId == tenantId && entry.Request.Status == RefundRequestStatus.Pending)
            .Select(entry => WithOrderAmounts(entry.TenantId, entry.Request))
            .OrderBy(request => request.CreatedAt)
            .Take(limit)
            .ToArray();
    }

    public async Task<RefundDecisionResult> DecideAsync(RefundDecisionCommand command, CancellationToken cancellationToken)
    {
        DecideCalls.Enqueue(command);
        await FailIfConfiguredAsync(cancellationToken);
        RefundDecisionRules.ThrowIfInvalidAmount(command.Action, command.Amount, nameof(command));

        // Like the Postgres store: an approval of a Pending request reads the remaining amount first, and fails without it.
        RefundBalance? balance = null;
        if (command.Action == RefundAction.Approve
            && _requests.TryGetValue(command.Id, out var peek)
            && peek.TenantId == command.TenantId
            && peek.Request.Status == RefundRequestStatus.Pending)
        {
            balance = (Balances is null
                ? new RefundBalance(0m, peek.Request.Amount)
                : await Balances.ReadAsync(command.TenantId, peek.Request, cancellationToken))
                ?? throw new InvalidOperationException("The refundable amount of the order is unknown.");
        }

        lock (_lock)
        {
            if (!_requests.TryGetValue(command.Id, out var entry) || entry.TenantId != command.TenantId)
            {
                return new RefundDecisionResult.NotFound();
            }

            var current = WithOrderAmounts(entry.TenantId, entry.Request);
            var required = Policy?.RequiredApprovals(command.TenantId, current)
                ?? (current.Kind == RefundRequestKind.Clawback ? 2 : 1);
            decimal? remaining = balance?.RemainingAfter(current.OrderReservedAmount);
            decimal? firstApprovedAmount = current.ApprovedBy.Count > 0 ? current.ApprovedAmount ?? current.Amount : null;
            var outcome = RefundDecisionRules.Decide(
                current.Status, current.ApprovedBy, required, command.Action, command.Approver, current.Amount, firstApprovedAmount,
                command.Amount, remaining);
            var approvedAmount = command.Amount ?? current.Amount;

            RefundRequestView decided;
            switch (outcome)
            {
                case RefundDecisionOutcome.AlreadyDecided:
                    return new RefundDecisionResult.AlreadyDecided(current.Status);
                case RefundDecisionOutcome.SameApprover:
                    return new RefundDecisionResult.SameApprover();
                case RefundDecisionOutcome.AmountTooHigh:
                    return new RefundDecisionResult.AmountTooHigh();
                case RefundDecisionOutcome.AmountDiffers:
                    return new RefundDecisionResult.AmountDiffers();
                case RefundDecisionOutcome.AmountExceedsRemaining:
                    return new RefundDecisionResult.AmountExceedsRemaining(remaining!.Value);
                case RefundDecisionOutcome.AwaitingSecondApproval:
                    decided = current with { ApprovedBy = [.. current.ApprovedBy, command.Approver], ApprovedAmount = approvedAmount };
                    break;
                case RefundDecisionOutcome.Approved:
                    decided = current with
                    {
                        Status = RefundRequestStatus.Approved,
                        DecidedAt = command.DecidedAt,
                        DecidedBy = command.Approver,
                        ApprovedBy = [.. current.ApprovedBy, command.Approver],
                        ApprovedAmount = approvedAmount,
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

    private RefundRequestView WithOrderAmounts(string tenantId, RefundRequestView request)
    {
        var others = _requests.Values
            .Where(entry => entry.TenantId == tenantId
                && entry.Request.Id != request.Id
                && entry.Request.OrderId == request.OrderId
                && entry.Request.Currency == request.Currency)
            .Select(entry => entry.Request)
            .ToArray();
        return request with
        {
            OrderExecutedAmount = Sum(others, RefundRequestStatus.Executed) + Sum(others, RefundRequestStatus.DeadLettered),
            OrderReservedAmount = Sum(others, RefundRequestStatus.Approved),
        };

        static decimal Sum(IEnumerable<RefundRequestView> requests, RefundRequestStatus status) =>
            requests.Where(other => other.Status == status).Sum(other => other.ApprovedAmount ?? other.Amount);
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
