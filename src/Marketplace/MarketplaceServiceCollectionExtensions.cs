using Microsoft.Extensions.DependencyInjection;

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
}
