namespace SupportPilot.Marketplace;

/// <summary>
/// A user with every order where they are the client or the freelancer (newest <c>CreatedAt</c> first)
/// and every dispute on those orders (newest <c>OpenedAt</c> first).
/// </summary>
public sealed record UserHistory(
    MarketplaceUser User,
    IReadOnlyList<Order> Orders,
    IReadOnlyList<Dispute> Disputes);
