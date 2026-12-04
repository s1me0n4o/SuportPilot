using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Refunds;

public static class RefundRequestServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <c>Refunds</c> options (validated on startup), the approval policy, the refund request store and
    /// the per-key rate limiter of <c>/refund-requests</c>. The store reuses the <c>NpgsqlDataSource</c> that
    /// <c>AddTickets</c> registers, so nothing connects here.
    /// </summary>
    public static IServiceCollection AddRefundRequests(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RefundOptions>()
            .Bind(configuration.GetSection(RefundOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RefundOptions>, RefundOptionsValidator>());
        services.AddSingleton<RefundApprovalPolicy>();
        services.AddSingleton<IRefundRequestStore, PostgresRefundRequestStore>();

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // One fixed window per API key name (unique per configuration), so each key has its own budget.
            options.AddPolicy(RefundRequestEndpoints.RateLimitPolicy, context =>
            {
                var rateLimit = context.RequestServices.GetRequiredService<IOptions<RefundOptions>>().Value.RateLimit;
                return RateLimitPartition.GetFixedWindowLimiter(
                    context.User.FindFirst(TenantClaims.KeyNameClaimType)?.Value ?? string.Empty,
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = rateLimit.PermitLimit,
                        Window = rateLimit.Window,
                        QueueLimit = 0,
                    });
            });
        });

        return services;
    }
}
