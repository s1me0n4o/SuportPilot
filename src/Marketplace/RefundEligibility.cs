namespace SupportPilot.Marketplace;

/// <summary>
/// Which orders and payments can be refunded through support: shared by the <c>issue_refund</c> proposal and the
/// <see cref="IMarketplaceRefundWriter"/> that executes an approved refund.
/// </summary>
public static class RefundEligibility
{
    /// <summary>An order that is still running, delivered or disputed.</summary>
    public static IReadOnlyList<OrderStatus> OrderStatuses { get; } =
        Array.AsReadOnly(new[] { OrderStatus.InProgress, OrderStatus.Delivered, OrderStatus.Disputed });

    /// <summary>A payment the platform still holds: not yet released and not already refunded.</summary>
    public static IReadOnlyList<PaymentStatus> PaymentStatuses { get; } =
        Array.AsReadOnly(new[] { PaymentStatus.Pending, PaymentStatus.OnHold });
}
