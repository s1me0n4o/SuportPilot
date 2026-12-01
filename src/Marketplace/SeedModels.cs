using System.Text.Json;

namespace SupportPilot.Marketplace;

// The JSON shape of SeedData/marketplace.json. Records inside a tenant do not repeat the tenant id.

internal sealed class SeedFile
{
    public required List<SeedTenant> Tenants { get; init; }
}

internal sealed class SeedTenant
{
    public required string TenantId { get; init; }

    // Kept as raw elements so that a record that fails to deserialize can be named by tenant and id.
    public required List<JsonElement> Users { get; init; }

    public required List<JsonElement> Orders { get; init; }

    public required List<JsonElement> Payments { get; init; }

    public required List<JsonElement> Disputes { get; init; }
}

internal sealed class SeedUser
{
    public required string Id { get; init; }

    public required string DisplayName { get; init; }

    public required UserRole Role { get; init; }

    public required string Country { get; init; }

    public required DateTimeOffset JoinedAt { get; init; }
}

internal sealed class SeedOrder
{
    public required string Id { get; init; }

    public required string ClientId { get; init; }

    public required string FreelancerId { get; init; }

    public required string Title { get; init; }

    public required decimal Amount { get; init; }

    public required string Currency { get; init; }

    public required OrderStatus Status { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset DueAt { get; init; }

    public DateTimeOffset? DeliveredAt { get; init; }
}

internal sealed class SeedPayment
{
    public required string Id { get; init; }

    public required string OrderId { get; init; }

    public required decimal Amount { get; init; }

    public required string Currency { get; init; }

    public required PaymentStatus Status { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public string? HoldReason { get; init; }

    public DateTimeOffset? ExpectedReleaseAt { get; init; }

    public DateTimeOffset? ReleasedAt { get; init; }
}

internal sealed class SeedDispute
{
    public required string Id { get; init; }

    public required string OrderId { get; init; }

    public required string OpenedById { get; init; }

    public required string Reason { get; init; }

    public required DisputeStatus Status { get; init; }

    public required DateTimeOffset OpenedAt { get; init; }

    public DateTimeOffset? ResolvedAt { get; init; }

    public string? Resolution { get; init; }
}
