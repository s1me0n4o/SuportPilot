using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace SupportPilot.Gateway.Authentication;

/// <summary>
/// Authenticates the <c>X-Api-Key</c> header against <see cref="ApiKeyRegistry"/>. The principal
/// carries only the key's tenant, role and name, plus its approver when it has one. Never logs the presented key or its hash.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ApiKeyRegistry registry)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string HeaderName = "X-Api-Key";
    public const string FailureMessage = "Invalid API key.";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderName, out var values))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (values.Count != 1 || string.IsNullOrEmpty(values[0])
            || !registry.TryAuthenticate(values[0]!, out var entry))
        {
            return Task.FromResult(AuthenticateResult.Fail(FailureMessage));
        }

        List<Claim> claims =
        [
            new(TenantClaims.TenantIdClaimType, entry.TenantId),
            new(TenantClaims.RoleClaimType, entry.Role.ToString()),
            new(TenantClaims.KeyNameClaimType, entry.Name),
        ];
        if (entry.Approver is not null)
        {
            claims.Add(new Claim(TenantClaims.ApproverClaimType, entry.Approver));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    // The same bodiless 401 for a missing, malformed, duplicated or unknown key.
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers[HeaderNames.WWWAuthenticate] = SchemeName;
        return Task.CompletedTask;
    }
}
