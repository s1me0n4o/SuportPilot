using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

/// <summary>Test-only keys, configured on <see cref="GatewayAppFactory"/> as hashes.</summary>
public static class TestApiKeys
{
    public const string AcmeTenant = "acme";
    public const string OtherTenant = "other-tenant";

    public const string Acme = "sp_test-acme-0000000000000000000000000000000000";
    public const string Other = "sp_test-other-000000000000000000000000000000000";

    /// <summary>The acme key with its last character changed: unknown to the Gateway.</summary>
    public static string AcmeOneCharChanged => Acme[..^1] + "1";

    public static IReadOnlyList<ApiKeyEntry> Entries { get; } =
    [
        new() { Name = "acme-test", TenantId = AcmeTenant, Sha256 = ApiKeyHasher.Hash(Acme) },
        new() { Name = "other-test", TenantId = OtherTenant, Sha256 = ApiKeyHasher.Hash(Other) },
    ];

    public static string KeyFor(string tenant) => tenant switch
    {
        AcmeTenant => Acme,
        OtherTenant => Other,
        _ => throw new ArgumentOutOfRangeException(nameof(tenant), tenant, "No test key for this tenant."),
    };
}
