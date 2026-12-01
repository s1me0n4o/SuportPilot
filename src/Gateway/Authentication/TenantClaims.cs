using System.Security.Claims;

namespace SupportPilot.Gateway.Authentication;

public static class TenantClaims
{
    public const string TenantIdClaimType = "supportpilot:tenant_id";

    /// <summary>The tenant of the authenticated API key. Throws when the principal has none.</summary>
    public static string GetTenantId(ClaimsPrincipal user) =>
        user.FindFirst(TenantIdClaimType)?.Value
        ?? throw new InvalidOperationException("The request has no authenticated tenant.");
}
