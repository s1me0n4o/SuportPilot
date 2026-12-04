using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

/// <summary>Test-only keys, configured on <see cref="GatewayAppFactory"/> as hashes.</summary>
public static class TestApiKeys
{
    public const string AcmeTenant = "acme";
    public const string OtherTenant = "other-tenant";

    public const string Acme = "sp_test-acme-0000000000000000000000000000000000";
    public const string Other = "sp_test-other-000000000000000000000000000000000";

    /// <summary><see cref="ApiKeyRole.RefundApprover"/> keys: they may decide refunds but not submit tickets.</summary>
    public const string AcmeApprover = "sp_test-acme-approver-00000000000000000000000000";
    public const string OtherApprover = "sp_test-other-approver-0000000000000000000000000";

    /// <summary>A second acme approver key, held by a different person, for the two-approval flow.</summary>
    public const string AcmeSecondApprover = "sp_test-acme-approver-2-000000000000000000000000";

    public const string AcmeApproverName = "acme-approver-test";
    public const string OtherApproverName = "other-approver-test";
    public const string AcmeSecondApproverName = "acme-approver-2-test";

    /// <summary>The people who hold the approver keys (<see cref="ApiKeyEntry.Approver"/>), distinct from the key names.</summary>
    public const string AcmeApproverPerson = "jane.doe@acme.test";
    public const string OtherApproverPerson = "olga.other";
    public const string AcmeSecondApproverPerson = "john.roe";

    /// <summary>The acme key with its last character changed: unknown to the Gateway.</summary>
    public static string AcmeOneCharChanged => Acme[..^1] + "1";

    public static IReadOnlyList<ApiKeyEntry> Entries { get; } =
    [
        new() { Name = "acme-test", TenantId = AcmeTenant, Sha256 = ApiKeyHasher.Hash(Acme) },
        new() { Name = "other-test", TenantId = OtherTenant, Sha256 = ApiKeyHasher.Hash(Other) },
        new() { Name = AcmeApproverName, TenantId = AcmeTenant, Sha256 = ApiKeyHasher.Hash(AcmeApprover), Role = ApiKeyRole.RefundApprover, Approver = AcmeApproverPerson },
        new() { Name = OtherApproverName, TenantId = OtherTenant, Sha256 = ApiKeyHasher.Hash(OtherApprover), Role = ApiKeyRole.RefundApprover, Approver = OtherApproverPerson },
        new() { Name = AcmeSecondApproverName, TenantId = AcmeTenant, Sha256 = ApiKeyHasher.Hash(AcmeSecondApprover), Role = ApiKeyRole.RefundApprover, Approver = AcmeSecondApproverPerson },
    ];

    public static string KeyFor(string tenant) => tenant switch
    {
        AcmeTenant => Acme,
        OtherTenant => Other,
        _ => throw new ArgumentOutOfRangeException(nameof(tenant), tenant, "No test key for this tenant."),
    };

    public static string ApproverKeyFor(string tenant) => tenant switch
    {
        AcmeTenant => AcmeApprover,
        OtherTenant => OtherApprover,
        _ => throw new ArgumentOutOfRangeException(nameof(tenant), tenant, "No test approver key for this tenant."),
    };
}
