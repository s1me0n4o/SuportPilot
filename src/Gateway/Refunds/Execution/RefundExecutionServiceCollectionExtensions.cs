using SupportPilot.Marketplace;

namespace SupportPilot.Gateway.Refunds.Execution;

public static class RefundExecutionServiceCollectionExtensions
{
    /// <summary>
    /// Registers the refund execution store and the executor, and the background <see cref="RefundExecutionService"/>
    /// only when <c>Refunds:Execution:Enabled</c> is true (read once, here). The options are bound and validated by
    /// <c>AddRefundRequests</c>, the store reuses the <c>NpgsqlDataSource</c> of <c>AddTickets</c>, and the executor
    /// needs an <see cref="IMarketplaceRefundWriter"/> (<c>AddSampleMarketplaceWithRefunds</c>).
    /// </summary>
    public static IServiceCollection AddRefundExecution(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IRefundExecutionStore, PostgresRefundExecutionStore>();
        services.AddSingleton<IRefundExecutor, RefundExecutor>();

        if (IsEnabled(configuration))
        {
            services.AddHostedService<RefundExecutionService>();
        }

        return services;
    }

    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetSection(RefundExecutionOptions.SectionName).GetValue<bool>(nameof(RefundExecutionOptions.Enabled));
}
