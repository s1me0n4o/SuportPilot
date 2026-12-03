using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SupportPilot.Marketplace;
using SupportPilot.McpServer.Tools;

namespace SupportPilot.McpServer.Context;

public static class McpServerServiceCollectionExtensions
{
    /// <summary>
    /// Registers the SupportPilot MCP server over the stdio transport: the validated <see cref="TicketContext"/>,
    /// the sample marketplace, the read tools and the write tools.
    /// </summary>
    public static IServiceCollection AddSupportPilotMcpServer(this IServiceCollection services, IConfiguration configuration) =>
        services.AddSupportPilotMcpServer(configuration, builder => builder.WithStdioServerTransport());

    /// <summary>
    /// Registers the SupportPilot MCP server with the transport <paramref name="configureTransport"/> adds. The
    /// <c>Ticket</c> section is validated on start, so a missing or invalid ticket context stops the host before it
    /// serves any MCP request.
    /// </summary>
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

        services.AddSampleMarketplace();

        var builder = services.AddMcpServer()
            .WithTools<MarketplaceReadTools>()
            .WithTools<MarketplaceWriteTools>();
        configureTransport(builder);
        return services;
    }
}
