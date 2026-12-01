using System.Text.Json.Serialization;

namespace SupportPilot.Marketplace;

/// <summary>
/// A payment for an order. An <see cref="PaymentStatus.OnHold"/> payment always has a
/// <see cref="HoldReason"/> and an <see cref="ExpectedReleaseAt"/>.
/// </summary>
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
    DateTimeOffset? ReleasedAt);

[JsonConverter(typeof(JsonStringEnumConverter<PaymentStatus>))]
public enum PaymentStatus
{
    Pending,
    OnHold,
    Released,
    Refunded,
}
