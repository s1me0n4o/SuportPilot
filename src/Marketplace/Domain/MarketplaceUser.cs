using System.Text.Json.Serialization;

namespace SupportPilot.Marketplace;

/// <summary>A sample marketplace user. Only a fictional display name: no email, phone or other personal data.</summary>
public sealed record MarketplaceUser(
    string Id,
    string TenantId,
    string DisplayName,
    UserRole Role,
    string Country,
    DateTimeOffset JoinedAt);

[JsonConverter(typeof(JsonStringEnumConverter<UserRole>))]
public enum UserRole
{
    Client,
    Freelancer,
}
