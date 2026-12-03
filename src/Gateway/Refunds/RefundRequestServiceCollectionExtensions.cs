namespace SupportPilot.Gateway.Refunds;

public static class RefundRequestServiceCollectionExtensions
{
    /// <summary>
    /// Registers the refund request store. It reuses the <c>NpgsqlDataSource</c> that <c>AddTickets</c> registers,
    /// so nothing connects here.
    /// </summary>
    public static IServiceCollection AddRefundRequests(this IServiceCollection services)
    {
        services.AddSingleton<IRefundRequestStore, PostgresRefundRequestStore>();
        return services;
    }
}
