using System.Text.Json.Serialization;

namespace SupportPilot.Marketplace;

/// <summary>An order between a client and a freelancer of the same tenant.</summary>
public sealed record Order(
    string Id,
    string TenantId,
    string ClientId,
    string FreelancerId,
    string Title,
    decimal Amount,
    string Currency,
    OrderStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset DueAt,
    DateTimeOffset? DeliveredAt);

[JsonConverter(typeof(JsonStringEnumConverter<OrderStatus>))]
public enum OrderStatus
{
    InProgress,
    Delivered,
    Completed,
    Cancelled,
    Disputed,
}
