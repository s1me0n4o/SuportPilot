using System.Collections.Concurrent;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// In-memory <see cref="IRefundRequestStore"/> over a fixed set of requests per tenant. It records calls, decides
/// only a Pending request of the given tenant, and can throw or wait until cancelled.
/// </summary>
internal sealed class FakeRefundRequestStore : IRefundRequestStore
{
    private readonly ConcurrentDictionary<Guid, (string TenantId, RefundRequestView Request)> _requests = new();

    public Exception? ExceptionToThrow { get; init; }

    public bool WaitUntilCancelled { get; init; }

    public bool ObservedCancellation { get; private set; }

    public ConcurrentQueue<(string TenantId, int Limit)> ListCalls { get; } = new();

    public ConcurrentQueue<(Guid Id, string TenantId, RefundRequestStatus Decision, string DecidedBy, DateTimeOffset DecidedAt)> DecideCalls { get; } = new();

    public FakeRefundRequestStore Add(string tenantId, RefundRequestView request)
    {
        _requests[request.Id] = (tenantId, request);
        return this;
    }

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

    public async Task<RefundDecisionResult> DecideAsync(
        Guid id, string tenantId, RefundRequestStatus decision, string decidedBy, DateTimeOffset decidedAt, CancellationToken cancellationToken)
    {
        DecideCalls.Enqueue((id, tenantId, decision, decidedBy, decidedAt));
        await FailIfConfiguredAsync(cancellationToken);

        if (!_requests.TryGetValue(id, out var entry) || entry.TenantId != tenantId)
        {
            return new RefundDecisionResult.NotFound();
        }

        if (entry.Request.Status != RefundRequestStatus.Pending)
        {
            return new RefundDecisionResult.AlreadyDecided(entry.Request.Status);
        }

        var decided = entry.Request with { Status = decision, DecidedAt = decidedAt, DecidedBy = decidedBy };
        _requests[id] = (tenantId, decided);
        return new RefundDecisionResult.Decided(decided);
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
