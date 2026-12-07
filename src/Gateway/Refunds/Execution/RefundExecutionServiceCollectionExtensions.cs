using SupportPilot.Gateway.Tickets;
using SupportPilot.Marketplace;

namespace SupportPilot.Gateway.Refunds.Execution;

public static class RefundExecutionServiceCollectionExtensions
{
    /// <summary>
    /// Registers the refund execution store, the executor and the single-instance lease, and the background
    /// <see cref="RefundExecutionService"/> only when <c>Refunds:Execution:Enabled</c> is true (read once, here). The
    /// options are bound and validated by <c>AddRefundRequests</c>, the store reuses the <c>NpgsqlDataSource</c> of
    /// <c>AddTickets</c>, the lease opens its own unpooled connections to the same <c>ConnectionStrings:Postgres</c>, and
    /// the executor needs an <see cref="IMarketplaceRefundWriter"/> (<c>AddLedgerMarketplaceWithRefunds</c>, shared and
    /// durable, or a process-local writer such as <c>AddSampleMarketplaceWithRefunds</c>). The service holds the lease and
    /// sends its fencing token with either; the registration of an <see cref="IProcessLocalRefundWriter"/> only decides
    /// whether a Gateway that finds the lease held elsewhere stops (process-local) or stands by (shared).
    /// </summary>
    public static IServiceCollection AddRefundExecution(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IRefundExecutionStore, PostgresRefundExecutionStore>();
        services.AddSingleton<IRefundExecutor, RefundExecutor>();
        services.AddSingleton<IRefundExecutorLease>(sp => new PostgresRefundExecutorLease(
            sp.GetRequiredService<IConfiguration>().GetRequiredConnectionString(TicketServiceCollectionExtensions.PostgresConnectionName)));

        if (IsEnabled(configuration))
        {
            services.AddHostedService<RefundExecutionService>();
        }

        return services;
    }

    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetSection(RefundExecutionOptions.SectionName).GetValue<bool>(nameof(RefundExecutionOptions.Enabled));
}
