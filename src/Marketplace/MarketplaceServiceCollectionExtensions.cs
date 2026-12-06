using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace SupportPilot.Marketplace;

public static class MarketplaceServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IMarketplaceReader"/> as a singleton over the embedded sample seed, and nothing that can
    /// write. The seed is loaded and validated here, so a broken seed fails at startup.
    /// </summary>
    /// <exception cref="InvalidOperationException">The embedded seed is invalid.</exception>
    public static IServiceCollection AddSampleMarketplace(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IMarketplaceReader>(new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded()));

        return services;
    }

    /// <summary>
    /// Registers one <see cref="InMemoryMarketplace"/> over the embedded sample seed as both
    /// <see cref="IMarketplaceReader"/>, <see cref="IMarketplaceRefundWriter"/> and
    /// <see cref="IProcessLocalRefundWriter"/>, so reads see the refunds it makes. Its state lives in this process only and
    /// is reset on restart.
    /// </summary>
    /// <exception cref="InvalidOperationException">The embedded seed is invalid.</exception>
    public static IServiceCollection AddSampleMarketplaceWithRefunds(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var marketplace = new InMemoryMarketplace(MarketplaceSeed.LoadEmbedded());
        services.AddSingleton<IMarketplaceReader>(marketplace);
        services.AddSingleton<IMarketplaceRefundWriter>(marketplace);
        services.AddSingleton<IProcessLocalRefundWriter>(marketplace);

        return services;
    }

    /// <summary>
    /// Registers <see cref="IMarketplaceReader"/> as a <see cref="LedgerMarketplace"/>: the embedded sample seed with the
    /// shared refund ledger (<see cref="IRefundLedgerReader"/>, a <see cref="PostgresRefundLedger"/> over the data source
    /// <paramref name="dataSource"/> returns) laid over it. Nothing that can write is registered. The seed is loaded and
    /// validated here; nothing connects until the first read.
    /// </summary>
    /// <exception cref="InvalidOperationException">The embedded seed is invalid.</exception>
    public static IServiceCollection AddLedgerMarketplace(
        this IServiceCollection services, Func<IServiceProvider, NpgsqlDataSource> dataSource)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSource);

        AddLedgerReader(services, MarketplaceSeed.LoadEmbedded(), dataSource);

        return services;
    }

    /// <summary>
    /// Registers the same reader as <see cref="AddLedgerMarketplace"/> plus <see cref="IMarketplaceRefundWriter"/> as a
    /// <see cref="PostgresRefundLedgerWriter"/> over the same seed and data source. The writer's state is shared and
    /// durable, so no <see cref="IProcessLocalRefundWriter"/> is registered.
    /// </summary>
    /// <exception cref="InvalidOperationException">The embedded seed is invalid.</exception>
    public static IServiceCollection AddLedgerMarketplaceWithRefunds(
        this IServiceCollection services, Func<IServiceProvider, NpgsqlDataSource> dataSource)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSource);

        var data = MarketplaceSeed.LoadEmbedded();
        AddLedgerReader(services, data, dataSource);
        services.AddSingleton<IMarketplaceRefundWriter>(sp => new PostgresRefundLedgerWriter(dataSource(sp), data));

        return services;
    }

    private static void AddLedgerReader(
        IServiceCollection services, MarketplaceData data, Func<IServiceProvider, NpgsqlDataSource> dataSource)
    {
        services.AddSingleton<IRefundLedgerReader>(sp => new PostgresRefundLedger(dataSource(sp)));
        services.AddSingleton<IMarketplaceReader>(sp => new LedgerMarketplace(data, sp.GetRequiredService<IRefundLedgerReader>()));
    }
}
