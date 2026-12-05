using System.Collections.Concurrent;
using SupportPilot.Gateway.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// In-memory <see cref="IRefundBalanceReader"/>. An order set with <see cref="Set"/> returns that balance (null:
/// unknown); any other order has nothing refunded and its whole proposed amount remaining. It records calls and can
/// throw.
/// </summary>
internal sealed class FakeRefundBalanceReader : IRefundBalanceReader
{
    private readonly ConcurrentDictionary<string, RefundBalance?> _balances = new(StringComparer.Ordinal);

    public Exception? ExceptionToThrow { get; set; }

    public ConcurrentQueue<(string TenantId, Guid RequestId)> Calls { get; } = new();

    public FakeRefundBalanceReader Set(string orderId, RefundBalance? balance)
    {
        _balances[orderId] = balance;
        return this;
    }

    public Task<RefundBalance?> ReadAsync(string tenantId, RefundRequestView request, CancellationToken cancellationToken)
    {
        Calls.Enqueue((tenantId, request.Id));
        cancellationToken.ThrowIfCancellationRequested();
        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        return Task.FromResult(_balances.TryGetValue(request.OrderId, out var balance) ? balance : new RefundBalance(0m, request.Amount));
    }
}
