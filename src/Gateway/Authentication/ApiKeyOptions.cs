using System.Text.Json.Serialization;

namespace SupportPilot.Gateway.Authentication;

/// <summary>
/// The API keys the Gateway accepts. Keys are configured as SHA-256 hashes only, through user
/// secrets or environment variables, never in an appsettings file.
/// </summary>
public sealed class ApiKeyOptions
{
    public const string SectionName = "ApiKeys";

    public List<ApiKeyEntry> Keys { get; set; } = [];
}

public sealed class ApiKeyEntry
{
    /// <summary>A unique label for the key, used in configuration errors (never the hash).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The tenant every request with this key acts for.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>The lowercase hex SHA-256 of the key (64 characters).</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>What the key may do. Defaults to <see cref="ApiKeyRole.Tickets"/>, so older entries keep working.</summary>
    public ApiKeyRole Role { get; set; } = ApiKeyRole.Tickets;

    /// <summary>
    /// The one person who holds the key (see <see cref="ApproverName"/>). Required for a
    /// <see cref="ApiKeyRole.RefundApprover"/> key and recorded as the decider; not allowed on a
    /// <see cref="ApiKeyRole.Tickets"/> key. Approver keys are never shared: one key per person and tenant.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Approver { get; set; }
}
