namespace SupportPilot.Gateway.Authentication;

/// <summary>
/// The authorization policies, one per <see cref="ApiKeyRole"/>. Each requires an authenticated key with that role:
/// no key or an invalid key gets 401, a key with another role gets 403.
/// </summary>
public static class AuthorizationPolicies
{
    public const string Tickets = nameof(ApiKeyRole.Tickets);
    public const string RefundApprover = nameof(ApiKeyRole.RefundApprover);
}
