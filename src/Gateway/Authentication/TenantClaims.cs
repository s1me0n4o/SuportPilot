using System.Security.Claims;

namespace SupportPilot.Gateway.Authentication;

public static class TenantClaims
{
    public const string TenantIdClaimType = "supportpilot:tenant_id";
    public const string RoleClaimType = "supportpilot:role";
    public const string KeyNameClaimType = "supportpilot:key_name";
    public const string ApproverClaimType = "supportpilot:approver";

    /// <summary>The tenant of the authenticated API key. Throws when the principal has none.</summary>
    public static string GetTenantId(ClaimsPrincipal user) =>
        user.FindFirst(TenantIdClaimType)?.Value
        ?? throw new InvalidOperationException("The request has no authenticated tenant.");

    /// <summary>The role of the authenticated API key. Throws when the principal has none or an unknown one.</summary>
    public static ApiKeyRole GetRole(ClaimsPrincipal user) =>
        ApiKeyRoleText.TryParse(user.FindFirst(RoleClaimType)?.Value, out var role)
            ? role
            : throw new InvalidOperationException("The request has no authenticated role.");

    /// <summary>The configured name of the authenticated API key. Throws when the principal has none.</summary>
    public static string GetKeyName(ClaimsPrincipal user) =>
        user.FindFirst(KeyNameClaimType)?.Value
        ?? throw new InvalidOperationException("The request has no authenticated key name.");

    /// <summary>The person who holds the authenticated approver key. Throws when the principal has none.</summary>
    public static string GetApprover(ClaimsPrincipal user) =>
        user.FindFirst(ApproverClaimType)?.Value
        ?? throw new InvalidOperationException("The request has no authenticated approver.");
}
