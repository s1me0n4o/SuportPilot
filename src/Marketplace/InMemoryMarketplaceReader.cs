namespace SupportPilot.Marketplace;

/// <summary>
/// <see cref="IMarketplaceReader"/> over an in-memory <see cref="MarketplaceData"/> snapshot. Every
/// lookup first selects the requested tenant, so only that tenant's records are ever read.
/// </summary>
public sealed class InMemoryMarketplaceReader : IMarketplaceReader
{
    private static readonly IReadOnlyList<Payment> NoPayments = Array.AsReadOnly(Array.Empty<Payment>());

    private readonly MarketplaceData _data;

    public InMemoryMarketplaceReader(MarketplaceData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        _data = data;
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
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<Order?>(cancellationToken);
        }

        return Task.FromResult(FindTenant(tenantId)?.Orders.GetValueOrDefault(orderId));
    }

    public Task<Payment?> GetPaymentAsync(string tenantId, string paymentId, CancellationToken cancellationToken)
    {
        Validate(tenantId, paymentId, nameof(paymentId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<Payment?>(cancellationToken);
        }

        return Task.FromResult(FindTenant(tenantId)?.Payments.GetValueOrDefault(paymentId));
    }

    public Task<IReadOnlyList<Payment>> GetOrderPaymentsAsync(string tenantId, string orderId, CancellationToken cancellationToken)
    {
        Validate(tenantId, orderId, nameof(orderId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<Payment>>(cancellationToken);
        }

        var tenant = FindTenant(tenantId);
        if (tenant is null || !tenant.Orders.ContainsKey(orderId))
        {
            return Task.FromResult(NoPayments);
        }

        var payments = tenant.Payments.Values
            .Where(payment => string.Equals(payment.OrderId, orderId, StringComparison.Ordinal))
            .OrderBy(payment => payment.CreatedAt)
            .ThenBy(payment => payment.Id, StringComparer.Ordinal)
            .ToArray();
        return Task.FromResult<IReadOnlyList<Payment>>(Array.AsReadOnly(payments));
    }

    public Task<UserHistory?> GetUserHistoryAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        Validate(tenantId, userId, nameof(userId));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<UserHistory?>(cancellationToken);
        }

        var tenant = FindTenant(tenantId);
        if (tenant is null || !tenant.Users.TryGetValue(userId, out var user))
        {
            return Task.FromResult<UserHistory?>(null);
        }

        var orders = tenant.Orders.Values
            .Where(order => string.Equals(order.ClientId, userId, StringComparison.Ordinal)
                || string.Equals(order.FreelancerId, userId, StringComparison.Ordinal))
            .OrderByDescending(order => order.CreatedAt)
            .ThenBy(order => order.Id, StringComparer.Ordinal)
            .ToArray();
        var orderIds = orders.Select(order => order.Id).ToHashSet(StringComparer.Ordinal);
        var disputes = tenant.Disputes.Values
            .Where(dispute => orderIds.Contains(dispute.OrderId))
            .OrderByDescending(dispute => dispute.OpenedAt)
            .ThenBy(dispute => dispute.Id, StringComparer.Ordinal)
            .ToArray();

        return Task.FromResult<UserHistory?>(new UserHistory(user, Array.AsReadOnly(orders), Array.AsReadOnly(disputes)));
    }

    private MarketplaceTenant? FindTenant(string tenantId) => _data.Tenants.GetValueOrDefault(tenantId);

    private static void Validate(string tenantId, string id, string idParameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(id, idParameterName);
    }
}
