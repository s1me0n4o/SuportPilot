namespace SupportPilot.Marketplace;

/// <summary>
/// Tenant-scoped, read-only access to the marketplace backend.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A null, empty or whitespace <c>tenantId</c> or id throws <see cref="ArgumentException"/>.</item>
/// <item>An unknown tenant, an unknown id and another tenant's id all return <c>null</c> (an empty
/// list for <see cref="GetOrderPaymentsAsync"/>); the three cases are indistinguishable.</item>
/// <item>Ids and tenant ids are compared ordinally and case-sensitively.</item>
/// <item>An already-cancelled token throws <see cref="OperationCanceledException"/>.</item>
/// <item>Results are immutable: returned lists cannot be changed.</item>
/// </list>
/// </remarks>
public interface IMarketplaceReader
{
    Task<MarketplaceUser?> GetUserAsync(string tenantId, string userId, CancellationToken cancellationToken);

    Task<Order?> GetOrderAsync(string tenantId, string orderId, CancellationToken cancellationToken);

    Task<Payment?> GetPaymentAsync(string tenantId, string paymentId, CancellationToken cancellationToken);

    /// <summary>The payments of an order, oldest <c>CreatedAt</c> first.</summary>
    Task<IReadOnlyList<Payment>> GetOrderPaymentsAsync(string tenantId, string orderId, CancellationToken cancellationToken);

    /// <summary>
    /// The user with their orders (as client or freelancer, newest <c>CreatedAt</c> first) and the
    /// disputes on those orders (newest <c>OpenedAt</c> first).
    /// </summary>
    Task<UserHistory?> GetUserHistoryAsync(string tenantId, string userId, CancellationToken cancellationToken);
}
