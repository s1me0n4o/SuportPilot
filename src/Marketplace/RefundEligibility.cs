namespace SupportPilot.Marketplace;

/// <summary>
/// Which orders and payments can be refunded through support: shared by the <c>issue_refund</c> proposal and the
/// <see cref="IMarketplaceRefundWriter"/> that executes an approved refund. A held-funds refund
/// (<see cref="PaymentRefundKind.HeldFunds"/>) uses <see cref="OrderStatuses"/> and <see cref="PaymentStatuses"/>; a
/// clawback (<see cref="PaymentRefundKind.Clawback"/>) uses <see cref="ClawbackOrderStatuses"/> and
/// <see cref="ClawbackPaymentStatuses"/>, and also needs <see cref="HasClawbackDispute"/>: the order's status alone is
/// not enough.
/// </summary>
public static class RefundEligibility
{
    /// <summary>An order that is still running, delivered or disputed.</summary>
    public static IReadOnlyList<OrderStatus> OrderStatuses { get; } =
        Array.AsReadOnly(new[] { OrderStatus.InProgress, OrderStatus.Delivered, OrderStatus.Disputed });

    /// <summary>A payment the platform still holds: not yet released and not already refunded.</summary>
    public static IReadOnlyList<PaymentStatus> PaymentStatuses { get; } =
        Array.AsReadOnly(new[] { PaymentStatus.Pending, PaymentStatus.OnHold });

    /// <summary>An order with an open dispute: the only time a released payment can be taken back.</summary>
    public static IReadOnlyList<OrderStatus> ClawbackOrderStatuses { get; } =
        Array.AsReadOnly(new[] { OrderStatus.Disputed });

    /// <summary>A payment already released to the freelancer.</summary>
    public static IReadOnlyList<PaymentStatus> ClawbackPaymentStatuses { get; } =
        Array.AsReadOnly(new[] { PaymentStatus.Released });

    /// <summary>The dispute statuses that allow a clawback: only a dispute that is still open.</summary>
    public static IReadOnlyList<DisputeStatus> ClawbackDisputeStatuses { get; } =
        Array.AsReadOnly(new[] { DisputeStatus.Open });

    /// <summary>
    /// Whether <paramref name="disputes"/> holds a dispute record on the order <paramref name="orderId"/>, opened by the
    /// order's client <paramref name="clientId"/> (both compared ordinally), whose status is in
    /// <see cref="ClawbackDisputeStatuses"/>. A clawback needs one, so an order whose status no longer matches its
    /// dispute records cannot be clawed back, and a dispute opened by the freelancer never leads to one.
    /// </summary>
    public static bool HasClawbackDispute(string orderId, string clientId, IEnumerable<Dispute> disputes)
    {
        ArgumentNullException.ThrowIfNull(orderId);
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentNullException.ThrowIfNull(disputes);
        return disputes.Any(dispute => string.Equals(dispute.OrderId, orderId, StringComparison.Ordinal)
            && string.Equals(dispute.OpenedById, clientId, StringComparison.Ordinal)
            && ClawbackDisputeStatuses.Contains(dispute.Status));
    }

    /// <summary>The order statuses a refund of <paramref name="kind"/> accepts.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a defined kind.</exception>
    public static IReadOnlyList<OrderStatus> OrderStatusesFor(PaymentRefundKind kind) => kind switch
    {
        PaymentRefundKind.HeldFunds => OrderStatuses,
        PaymentRefundKind.Clawback => ClawbackOrderStatuses,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown refund kind."),
    };

    /// <summary>The payment statuses a refund of <paramref name="kind"/> accepts.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a defined kind.</exception>
    public static IReadOnlyList<PaymentStatus> PaymentStatusesFor(PaymentRefundKind kind) => kind switch
    {
        PaymentRefundKind.HeldFunds => PaymentStatuses,
        PaymentRefundKind.Clawback => ClawbackPaymentStatuses,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown refund kind."),
    };
}
