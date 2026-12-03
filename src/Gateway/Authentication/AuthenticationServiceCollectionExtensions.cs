using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace SupportPilot.Gateway.Authentication;

public static class AuthenticationServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <c>ApiKey</c> scheme as the default, with the keys from <c>ApiKeys:Keys</c>
    /// validated on startup, and authorization with one policy per <see cref="ApiKeyRole"/>.
    /// </summary>
    public static IServiceCollection AddApiKeyAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ApiKeyOptions>()
            .Bind(configuration.GetSection(ApiKeyOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ApiKeyOptions>, ApiKeyOptionsValidator>());
        services.AddSingleton<ApiKeyRegistry>();

        services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null);
        services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthorizationPolicies.Tickets, policy =>
                policy.RequireAuthenticatedUser().RequireClaim(TenantClaims.RoleClaimType, nameof(ApiKeyRole.Tickets)));
            options.AddPolicy(AuthorizationPolicies.RefundApprover, policy =>
                policy.RequireAuthenticatedUser().RequireClaim(TenantClaims.RoleClaimType, nameof(ApiKeyRole.RefundApprover)));
        });

        return services;
    }
}
