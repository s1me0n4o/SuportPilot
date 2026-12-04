using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

public class ApiKeyOptionsValidatorTests
{
    private static readonly string HashA = ApiKeyHasher.Hash("sp_validator-test-a");
    private static readonly string HashB = ApiKeyHasher.Hash("sp_validator-test-b");
    private static readonly string HashC = ApiKeyHasher.Hash("sp_validator-test-c");

    [Fact]
    public void ValidKeys_Succeed()
    {
        var result = Validate(Entry("acme-main", "acme", HashA), Entry("acme-rotated", "acme", HashB));

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void NoKeys_Succeed()
    {
        Assert.True(new ApiKeyOptionsValidator().Validate(null, new ApiKeyOptions()).Succeeded);
    }

    // Keyed by description so the theory data stays serializable.
    private static readonly Dictionary<string, (ApiKeyEntry[] Entries, string ExpectedMessage)> InvalidConfigs = new()
    {
        ["empty name"] = ([Entry("", "acme", HashA)], "ApiKeys:Keys:0: Name is required"),
        ["blank name"] = ([Entry("  ", "acme", HashA)], "Name is required"),
        ["duplicate name"] = ([Entry("main", "acme", HashA), Entry("main", "other-tenant", HashB)], "ApiKeys:Keys:1 ('main'): Name is used by another key"),
        ["uppercase tenant"] = ([Entry("main", "ACME", HashA)], "ApiKeys:Keys:0 ('main'): TenantId"),
        ["path tenant"] = ([Entry("main", "../x", HashA)], "TenantId"),
        ["empty tenant"] = ([Entry("main", "", HashA)], "TenantId"),
        ["uppercase hash"] = ([Entry("main", "acme", HashA.ToUpperInvariant())], "Sha256 must be exactly 64 lowercase hex characters"),
        ["63-char hash"] = ([Entry("main", "acme", HashA[..63])], "Sha256 must be exactly 64 lowercase hex characters"),
        ["65-char hash"] = ([Entry("main", "acme", HashA + "0")], "Sha256 must be exactly 64 lowercase hex characters"),
        ["non-hex hash"] = ([Entry("main", "acme", "g" + HashA[1..])], "Sha256 must be exactly 64 lowercase hex characters"),
        ["hash with trailing newline"] = ([Entry("main", "acme", HashA[..63] + "\n")], "Sha256 must be exactly 64 lowercase hex characters"),
        ["empty hash"] = ([Entry("main", "acme", "")], "Sha256 must be exactly 64 lowercase hex characters"),
        ["duplicate hash, same tenant"] = ([Entry("a", "acme", HashA), Entry("b", "acme", HashA)], "ApiKeys:Keys:1 ('b'): Sha256 is used by another key"),
        ["duplicate hash, other tenant"] = ([Entry("a", "acme", HashA), Entry("b", "other-tenant", HashA)], "Sha256 is used by another key"),
        ["undefined role"] = ([Entry("main", "acme", HashA, (ApiKeyRole)7)], "ApiKeys:Keys:0 ('main'): Role must be one of Tickets, RefundApprover."),
        ["negative role"] = ([Entry("main", "acme", HashA, (ApiKeyRole)(-1))], "Role must be one of Tickets, RefundApprover."),
        ["approver key without approver"] = ([Entry("appr", "acme", HashA, ApiKeyRole.RefundApprover)], "ApiKeys:Keys:0 ('appr'): Approver is required for a RefundApprover key"),
        ["approver key with empty approver"] = ([Entry("appr", "acme", HashA, ApiKeyRole.RefundApprover, "")], "ApiKeys:Keys:0 ('appr'): Approver is required"),
        ["uppercase approver"] = ([Entry("appr", "acme", HashA, ApiKeyRole.RefundApprover, "Jane")], "Approver is required"),
        ["approver with space"] = ([Entry("appr", "acme", HashA, ApiKeyRole.RefundApprover, "jane doe")], "Approver is required"),
        ["65-char approver"] = ([Entry("appr", "acme", HashA, ApiKeyRole.RefundApprover, new string('a', 65))], "Approver is required"),
        ["approver with trailing newline"] = ([Entry("appr", "acme", HashA, ApiKeyRole.RefundApprover, "jane\n")], "Approver is required"),
        ["tickets key with approver"] = ([Entry("main", "acme", HashA, ApiKeyRole.Tickets, "jane")], "ApiKeys:Keys:0 ('main'): Approver is only allowed on a RefundApprover key"),
        ["tickets key with empty approver"] = ([Entry("main", "acme", HashA, ApiKeyRole.Tickets, "")], "Approver is only allowed on a RefundApprover key"),
        ["two approver keys, same tenant and approver"] = (
            [Entry("appr-1", "acme", HashA, ApiKeyRole.RefundApprover, "jane"), Entry("appr-2", "acme", HashB, ApiKeyRole.RefundApprover, "jane")],
            "ApiKeys:Keys:1 ('appr-2'): Approver is used by another RefundApprover key of the same tenant (one key per human approver)"),
    };

    public static TheoryData<string> InvalidConfigNames => new(InvalidConfigs.Keys);

    [Theory]
    [MemberData(nameof(InvalidConfigNames))]
    public void InvalidEntry_FailsWithoutRevealingHash(string description)
    {
        var (entries, expectedMessage) = InvalidConfigs[description];

        var result = Validate(entries);

        Assert.True(result.Failed, description);
        Assert.Contains(expectedMessage, result.FailureMessage, StringComparison.Ordinal);
        foreach (var entry in entries.Where(entry => entry.Sha256.Length > 0))
        {
            Assert.DoesNotContain(entry.Sha256, result.FailureMessage, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Role_DefaultsToTickets()
    {
        Assert.Equal(ApiKeyRole.Tickets, new ApiKeyEntry().Role);
    }

    [Fact]
    public void BothRoles_Succeed()
    {
        var result = Validate(Entry("acme-main", "acme", HashA), Entry("acme-approver", "acme", HashB, ApiKeyRole.RefundApprover, "jane.doe"));

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void SameApprover_InTwoTenants_Succeeds()
    {
        var result = Validate(
            Entry("acme-approver", "acme", HashA, ApiKeyRole.RefundApprover, "jane.doe@example.com"),
            Entry("other-approver", "other-tenant", HashB, ApiKeyRole.RefundApprover, "jane.doe@example.com"));

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void TwoApprovers_InOneTenant_Succeed()
    {
        var result = Validate(
            Entry("acme-approver-1", "acme", HashA, ApiKeyRole.RefundApprover, "jane"),
            Entry("acme-approver-2", "acme", HashB, ApiKeyRole.RefundApprover, "john"),
            Entry("acme-main", "acme", HashC));

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void SeveralErrors_AreAllReported()
    {
        var result = Validate(Entry("", "ACME", "nope"));

        Assert.Equal(3, result.Failures!.Count());
    }

    private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(params ApiKeyEntry[] entries) =>
        new ApiKeyOptionsValidator().Validate(null, new ApiKeyOptions { Keys = [.. entries] });

    private static ApiKeyEntry Entry(string name, string tenantId, string sha256, ApiKeyRole role = ApiKeyRole.Tickets, string? approver = null) =>
        new() { Name = name, TenantId = tenantId, Sha256 = sha256, Role = role, Approver = approver };
}
