using Microsoft.Extensions.DependencyInjection;

namespace SupportPilot.Marketplace;

public static class MarketplaceServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IMarketplaceReader"/> as a singleton over the embedded sample seed. The seed
    /// is loaded and validated here, so a broken seed fails at startup.
    /// </summary>
    /// <exception cref="InvalidOperationException">The embedded seed is invalid.</exception>
    public static IServiceCollection AddSampleMarketplace(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IMarketplaceReader>(new InMemoryMarketplaceReader(MarketplaceSeed.LoadEmbedded()));

        return services;
    }
}
