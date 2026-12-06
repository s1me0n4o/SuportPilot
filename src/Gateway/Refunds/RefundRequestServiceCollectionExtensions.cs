using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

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
        // Reads the IMarketplaceReader that AddLedgerMarketplaceWithRefunds registers (the shared ledger the executor refunds
        // through).
        services.AddSingleton<IRefundBalanceReader, MarketplaceRefundBalanceReader>();
        services.AddSingleton<IRefundRequestStore, PostgresRefundRequestStore>();

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(RefundRequestEndpoints.RateLimitPolicy, context => RefundRateLimitPartition.For(
                context.User,
                context.RequestServices.GetRequiredService<IOptions<RefundOptions>>().Value.RateLimit));
        });

        return services;
    }
}
