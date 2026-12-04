using System.Security.Claims;
using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

public class TenantClaimsTests
{
    [Fact]
    public void Getters_ReadTheKeyClaims()
    {
        var user = Principal(
            new(TenantClaims.TenantIdClaimType, "acme"),
            new(TenantClaims.RoleClaimType, "RefundApprover"),
            new(TenantClaims.KeyNameClaimType, "acme-approver"),
            new(TenantClaims.ApproverClaimType, "jane.doe"));

        Assert.Equal("acme", TenantClaims.GetTenantId(user));
        Assert.Equal(ApiKeyRole.RefundApprover, TenantClaims.GetRole(user));
        Assert.Equal("acme-approver", TenantClaims.GetKeyName(user));
        Assert.Equal("jane.doe", TenantClaims.GetApprover(user));
        Assert.Equal("supportpilot:approver", TenantClaims.ApproverClaimType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Admin")]
    [InlineData("refundapprover")]
    [InlineData("1")]
    public void GetRole_MissingOrUnknown_Throws(string? role)
    {
        var user = role is null ? Principal() : Principal(new Claim(TenantClaims.RoleClaimType, role));

        Assert.Throws<InvalidOperationException>(() => TenantClaims.GetRole(user));
    }

    [Fact]
    public void GetKeyName_Missing_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => TenantClaims.GetKeyName(Principal()));
    }

    [Fact]
    public void GetApprover_Missing_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => TenantClaims.GetApprover(Principal(new Claim(TenantClaims.KeyNameClaimType, "acme-approver"))));
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, ApiKeyAuthenticationHandler.SchemeName));
}
