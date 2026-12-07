using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using SupportPilot.Marketplace;
using SupportPilot.McpServer.Tools;

namespace SupportPilot.McpServer.Context;

public static class McpServerServiceCollectionExtensions
{
    /// <summary>
    /// Registers the SupportPilot MCP server over the stdio transport: the validated <see cref="TicketContext"/>,
    /// the sample marketplace with the shared refund ledger, the read tools and the write tools.
    /// </summary>
    public static IServiceCollection AddSupportPilotMcpServer(this IServiceCollection services, IConfiguration configuration) =>
        services.AddSupportPilotMcpServer(configuration, builder => builder.WithStdioServerTransport());

    /// <summary>
    /// Registers the SupportPilot MCP server with the transport <paramref name="configureTransport"/> adds. The
    /// <c>Ticket</c> section and <c>ConnectionStrings:Marketplace</c> are validated on start, so a missing or invalid
    /// ticket context or connection string stops the host before it serves any MCP request.
    /// </summary>
    /// <remarks>
    /// The marketplace is the embedded seed with the refund ledger read over <c>ConnectionStrings:Marketplace</c>
    /// (<see cref="LedgerMarketplace"/>), so the tools see the refunds the Gateway executed. No refund writer is
    /// registered: the server only proposes refunds. The <see cref="NpgsqlDataSource"/> is added only when none is
    /// registered yet, and tests can replace <see cref="IRefundLedgerReader"/> to run without a database. Nothing
    /// connects until the first read, and the connection string is never logged.
    /// </remarks>
    public static IServiceCollection AddSupportPilotMcpServer(
        this IServiceCollection services, IConfiguration configuration, Action<IMcpServerBuilder> configureTransport)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configureTransport);

        services.AddOptions<TicketContextOptions>()
            .Bind(configuration.GetSection(TicketContextOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TicketContextOptions>, TicketContextOptionsValidator>());
        services.AddSingleton(provider =>
        {
            // Value runs the validator, so an invalid context never reaches a tool.
            var options = provider.GetRequiredService<IOptions<TicketContextOptions>>().Value;
            return new TicketContext(options.TenantId!, options.RequesterId!);
        });

        services.AddOptions<MarketplaceStoreOptions>()
            .Configure(options => options.ConnectionString = configuration.GetConnectionString(MarketplaceStoreOptions.ConnectionStringName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MarketplaceStoreOptions>, MarketplaceStoreOptionsValidator>());
        // Value runs the validator, so an invalid connection string never reaches Npgsql.
        services.TryAddSingleton(provider => NpgsqlDataSource.Create(
            provider.GetRequiredService<IOptions<MarketplaceStoreOptions>>().Value.ConnectionString!));
        services.AddLedgerMarketplace(provider => provider.GetRequiredService<NpgsqlDataSource>());

        var builder = services.AddMcpServer()
            .WithTools<MarketplaceReadTools>()
            .WithTools<MarketplaceWriteTools>();
        configureTransport(builder);
        return services;
    }
}
