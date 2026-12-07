using System.Collections.Frozen;

namespace SupportPilot.Marketplace;

/// <summary>
/// The sample marketplace as every process sees it: the frozen <see cref="MarketplaceData"/> seed (users, orders,
/// payments, disputes) with the shared refund ledger (<see cref="IRefundLedgerReader"/>) laid over it. A payment's
/// refunded amount is the seed's plus its ledger amount, and a payment refunded in full is
/// <see cref="PaymentStatus.Refunded"/>; an order whose payments the ledger has refunded in full is
/// <see cref="OrderStatus.Cancelled"/>. Users and disputes come from the seed only.
/// </summary>
/// <remarks>
/// Every lookup first selects the requested tenant in the seed and asks the ledger for that tenant's payments only. An
/// argument that fails validation throws before any ledger call, and an unknown tenant or id makes none. A ledger
/// exception (or cancellation) propagates: the reader never falls back to the seed amounts.
/// </remarks>
public sealed class LedgerMarketplace : IMarketplaceReader
{
    private static readonly IReadOnlyList<Payment> NoPayments = Array.AsReadOnly(Array.Empty<Payment>());

    private readonly MarketplaceData _data;
    private readonly IRefundLedgerReader _ledger;

    // The seed payments of each order, oldest CreatedAt first, per tenant.
    private readonly FrozenDictionary<string, FrozenDictionary<string, Payment[]>> _orderPayments;

    public LedgerMarketplace(MarketplaceData data, IRefundLedgerReader ledger)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(ledger);
        _data = data;
        _ledger = ledger;
        _orderPayments = data.Tenants.ToFrozenDictionary(
            tenant => tenant.Key,
            tenant => tenant.Value.Orders.Keys.ToFrozenDictionary(
                orderId => orderId,
                orderId => tenant.Value.Payments.Values
                    .Where(payment => string.Equals(payment.OrderId, orderId, StringComparison.Ordinal))
                    .OrderBy(payment => payment.CreatedAt)
                    .ThenBy(payment => payment.Id, StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    public Task<MarketplaceUser?> GetUserAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        Validate(tenantId, userId, nameof(userId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<MarketplaceUser?>(cancellationToken);
        }

        return Task.FromResult(FindTenant(tenantId)?.Users.GetValueOrDefault(userId));
    }

    public Task<Order?> GetOrderAsync(string tenantId, string orderId, CancellationToken cancellationToken)
    {
        Validate(tenantId, orderId, nameof(orderId));
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<Order?>(cancellationToken)
            : GetOrderCoreAsync(tenantId, orderId, cancellationToken);
    }

    private async Task<Order?> GetOrderCoreAsync(string tenantId, string orderId, CancellationToken cancellationToken)
    {
        var order = FindTenant(tenantId)?.Orders.GetValueOrDefault(orderId);
        if (order is null)
        {
            return null;
        }

        var seedPayments = _orderPayments[tenantId][orderId];
        var ledger = await ReadLedgerAsync(tenantId, seedPayments, cancellationToken);
        return RefundLedgerOverlay.Apply(order, RefundLedgerOverlay.Apply(seedPayments, ledger), ledger);
    }

    public Task<Payment?> GetPaymentAsync(string tenantId, string paymentId, CancellationToken cancellationToken)
    {
        Validate(tenantId, paymentId, nameof(paymentId));
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<Payment?>(cancellationToken)
            : GetPaymentCoreAsync(tenantId, paymentId, cancellationToken);
    }

    private async Task<Payment?> GetPaymentCoreAsync(string tenantId, string paymentId, CancellationToken cancellationToken)
    {
        var payment = FindTenant(tenantId)?.Payments.GetValueOrDefault(paymentId);
        if (payment is null)
        {
            return null;
        }

        var ledger = await ReadLedgerAsync(tenantId, [payment], cancellationToken);
        return RefundLedgerOverlay.Apply(payment, ledger.TryGetValue(payment.Id, out var amount) ? amount : null);
    }

    public Task<IReadOnlyList<Payment>> GetOrderPaymentsAsync(string tenantId, string orderId, CancellationToken cancellationToken)
    {
        Validate(tenantId, orderId, nameof(orderId));
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<IReadOnlyList<Payment>>(cancellationToken)
            : GetOrderPaymentsCoreAsync(tenantId, orderId, cancellationToken);
    }

    private async Task<IReadOnlyList<Payment>> GetOrderPaymentsCoreAsync(string tenantId, string orderId, CancellationToken cancellationToken)
    {
        if (_orderPayments.GetValueOrDefault(tenantId)?.GetValueOrDefault(orderId) is not { } seedPayments)
        {
            return NoPayments;
        }

        var ledger = await ReadLedgerAsync(tenantId, seedPayments, cancellationToken);
        return Array.AsReadOnly(RefundLedgerOverlay.Apply(seedPayments, ledger));
    }

    public Task<UserHistory?> GetUserHistoryAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        Validate(tenantId, userId, nameof(userId));
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<UserHistory?>(cancellationToken)
            : GetUserHistoryCoreAsync(tenantId, userId, cancellationToken);
    }

    private async Task<UserHistory?> GetUserHistoryCoreAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        var tenant = FindTenant(tenantId);
        if (tenant is null || !tenant.Users.TryGetValue(userId, out var user))
        {
            return null;
        }

        var seedOrders = tenant.Orders.Values
            .Where(order => string.Equals(order.ClientId, userId, StringComparison.Ordinal)
                || string.Equals(order.FreelancerId, userId, StringComparison.Ordinal))
            .OrderByDescending(order => order.CreatedAt)
            .ThenBy(order => order.Id, StringComparer.Ordinal)
            .ToArray();
        var orderPayments = _orderPayments[tenantId];

        // One ledger call for the payments of every order in the history.
        var ledger = await ReadLedgerAsync(
            tenantId, seedOrders.SelectMany(order => orderPayments[order.Id]).ToArray(), cancellationToken);
        var orders = seedOrders
            .Select(order => RefundLedgerOverlay.Apply(order, RefundLedgerOverlay.Apply(orderPayments[order.Id], ledger), ledger))
            .ToArray();

        var orderIds = seedOrders.Select(order => order.Id).ToHashSet(StringComparer.Ordinal);
        var disputes = tenant.Disputes.Values
            .Where(dispute => orderIds.Contains(dispute.OrderId))
            .OrderByDescending(dispute => dispute.OpenedAt)
            .ThenBy(dispute => dispute.Id, StringComparer.Ordinal)
            .ToArray();

        return new UserHistory(user, Array.AsReadOnly(orders), Array.AsReadOnly(disputes));
    }

    private async Task<IReadOnlyDictionary<string, decimal>> ReadLedgerAsync(
        string tenantId, IReadOnlyCollection<Payment> payments, CancellationToken cancellationToken)
    {
        if (payments.Count == 0)
        {
            return FrozenDictionary<string, decimal>.Empty;
        }

        var paymentIds = Array.AsReadOnly(payments.Select(payment => payment.Id).ToArray());
        return await _ledger.GetRefundedAmountsAsync(tenantId, paymentIds, cancellationToken);
    }

    private MarketplaceTenant? FindTenant(string tenantId) => _data.Tenants.GetValueOrDefault(tenantId);

    private static void Validate(string tenantId, string id, string idParameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(id, idParameterName);
    }
}
