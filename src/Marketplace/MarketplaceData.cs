using System.Collections.Frozen;

namespace SupportPilot.Marketplace;

/// <summary>
/// An immutable, validated snapshot of the sample marketplace, built by <see cref="MarketplaceSeed"/>.
/// Its shape is internal: read it through <see cref="IMarketplaceReader"/>.
/// </summary>
public sealed class MarketplaceData
{
    internal MarketplaceData(IEnumerable<MarketplaceTenant> tenants)
    {
        Tenants = tenants.ToFrozenDictionary(tenant => tenant.TenantId, StringComparer.Ordinal);
    }

    /// <summary>The tenants by tenant id (ordinal, case-sensitive).</summary>
    internal FrozenDictionary<string, MarketplaceTenant> Tenants { get; }
}

/// <summary>One tenant's records, each type keyed by id (ordinal, case-sensitive).</summary>
internal sealed class MarketplaceTenant
{
    public MarketplaceTenant(
        string tenantId,
        IEnumerable<MarketplaceUser> users,
        IEnumerable<Order> orders,
        IEnumerable<Payment> payments,
        IEnumerable<Dispute> disputes)
    {
        TenantId = tenantId;
        Users = users.ToFrozenDictionary(user => user.Id, StringComparer.Ordinal);
        Orders = orders.ToFrozenDictionary(order => order.Id, StringComparer.Ordinal);
        Payments = payments.ToFrozenDictionary(payment => payment.Id, StringComparer.Ordinal);
        Disputes = disputes.ToFrozenDictionary(dispute => dispute.Id, StringComparer.Ordinal);
    }

    public string TenantId { get; }

    public FrozenDictionary<string, MarketplaceUser> Users { get; }

    public FrozenDictionary<string, Order> Orders { get; }

    public FrozenDictionary<string, Payment> Payments { get; }

    public FrozenDictionary<string, Dispute> Disputes { get; }
}
