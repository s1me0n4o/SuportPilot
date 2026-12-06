using System.Collections.Concurrent;

namespace SupportPilot.Marketplace.Tests;

/// <summary>
/// An in-memory <see cref="IRefundLedgerReader"/> keyed by tenant and payment id. It records the tenant and ids of
/// every call, can throw a given exception, and can wait until its call is cancelled.
/// </summary>
internal sealed class FakeRefundLedger : IRefundLedgerReader
{
    private readonly ConcurrentDictionary<(string TenantId, string PaymentId), decimal> _rows = new();

    public ConcurrentQueue<(string TenantId, string[] PaymentIds)> Calls { get; } = new();

    public Exception? ThrowOnCall { get; set; }

    public bool WaitUntilCancelled { get; set; }

    public FakeRefundLedger Set(string tenantId, string paymentId, decimal amount)
    {
        _rows[(tenantId, paymentId)] = amount;
        return this;
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetRefundedAmountsAsync(
        string tenantId, IReadOnlyCollection<string> paymentIds, CancellationToken cancellationToken)
    {
        Calls.Enqueue((tenantId, paymentIds.ToArray()));
        if (WaitUntilCancelled)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (ThrowOnCall is not null)
        {
            throw ThrowOnCall;
        }

        return paymentIds
            .Where(paymentId => _rows.ContainsKey((tenantId, paymentId)))
            .ToDictionary(paymentId => paymentId, paymentId => _rows[(tenantId, paymentId)], StringComparer.Ordinal);
    }
}
