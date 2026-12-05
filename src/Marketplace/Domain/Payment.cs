using System.Text.Json.Serialization;

namespace SupportPilot.Marketplace;

/// <summary>
/// A payment for an order. An <see cref="PaymentStatus.OnHold"/> payment always has a
/// <see cref="HoldReason"/> and an <see cref="ExpectedReleaseAt"/>.
/// </summary>
/// <remarks>
/// <see cref="RefundedAmount"/> is how much of <see cref="Amount"/> has been refunded so far. Invariant:
/// <c>0 &lt;= RefundedAmount &lt;= Amount</c>, and <see cref="Status"/> is <see cref="PaymentStatus.Refunded"/> exactly
/// when <c>RefundedAmount == Amount</c>. A partly refunded payment keeps its status and fields.
/// </remarks>
public sealed record Payment(
    string Id,
    string TenantId,
    string OrderId,
    decimal Amount,
    string Currency,
    PaymentStatus Status,
    DateTimeOffset CreatedAt,
    string? HoldReason,
    DateTimeOffset? ExpectedReleaseAt,
    DateTimeOffset? ReleasedAt,
    decimal RefundedAmount)
{
    /// <summary>What is left to refund: <see cref="Amount"/> minus <see cref="RefundedAmount"/>.</summary>
    public decimal RemainingAmount => Amount - RefundedAmount;
}

[JsonConverter(typeof(JsonStringEnumConverter<PaymentStatus>))]
public enum PaymentStatus
{
    Pending,
    OnHold,
    Released,
    Refunded,
}
