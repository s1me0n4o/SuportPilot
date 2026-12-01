using System.Text.Json.Serialization;

namespace SupportPilot.Marketplace;

/// <summary>
/// A dispute on an order. A <see cref="DisputeStatus.Resolved"/> dispute always has a
/// <see cref="Resolution"/> and a <see cref="ResolvedAt"/>.
/// </summary>
public sealed record Dispute(
    string Id,
    string TenantId,
    string OrderId,
    string OpenedById,
    string Reason,
    DisputeStatus Status,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ResolvedAt,
    string? Resolution);

[JsonConverter(typeof(JsonStringEnumConverter<DisputeStatus>))]
public enum DisputeStatus
{
    Open,
    UnderReview,
    Resolved,
}
