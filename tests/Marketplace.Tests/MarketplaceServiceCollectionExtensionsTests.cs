using Microsoft.Extensions.DependencyInjection;

namespace SupportPilot.Marketplace.Tests;

public class MarketplaceServiceCollectionExtensionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AddSampleMarketplace_RegistersSingletonReaderOverSeed()
    {
        var services = new ServiceCollection();

        var returned = services.AddSampleMarketplace();
        using var provider = services.BuildServiceProvider();

        Assert.Same(services, returned);
        var descriptor = Assert.Single(services, service => service.ServiceType == typeof(IMarketplaceReader));
        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
        var first = provider.GetRequiredService<IMarketplaceReader>();
        var second = provider.GetRequiredService<IMarketplaceReader>();
        Assert.Same(first, second);
        Assert.IsType<InMemoryMarketplaceReader>(first);

        Assert.Equal("Logo redesign", (await first.GetOrderAsync("acme", "ord-1001", Ct))?.Title);
        Assert.Equal("Data pipeline audit", (await first.GetOrderAsync("globex", "ord-1001", Ct))?.Title);
    }

    [Fact]
    public void AddSampleMarketplace_NullServices_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => MarketplaceServiceCollectionExtensions.AddSampleMarketplace(null!));
    }
}
