using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Gateway.Tickets.Outbox;

namespace SupportPilot.Gateway.Tests.Tickets;

public class TicketOutboxRegistrationTests : IClassFixture<GatewayAppFactory>
{
    private readonly GatewayAppFactory _factory;

    public TicketOutboxRegistrationTests(GatewayAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void AddTickets_ByDefault_RegistersRelayAndStore()
    {
        var services = Register();

        Assert.Single(services, IsRelay);
        Assert.Single(
            services,
            descriptor => descriptor.ServiceType == typeof(ITicketOutboxStore)
                && descriptor.ImplementationType == typeof(PostgresTicketOutboxStore));
    }

    [Theory]
    [InlineData("false")]
    [InlineData("False")]
    public void AddTickets_Disabled_DoesNotRegisterRelay(string value)
    {
        var services = Register(("Tickets:Outbox:Enabled", value));

        Assert.DoesNotContain(services, IsRelay);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(ITicketOutboxStore));
    }

    [Fact]
    public void AddTickets_Enabled_RegistersRelay()
    {
        Assert.Single(Register(("Tickets:Outbox:Enabled", "true")), IsRelay);
    }

    [Fact]
    public void DefaultOptions_PassValidation()
    {
        using var provider = Register().BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<TicketOutboxOptions>>().Value;
        Assert.True(options.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(5), options.PollInterval);
        Assert.Equal(50, options.BatchSize);
    }

    [Theory]
    [InlineData("00:00:01", "1")]
    [InlineData("01:00:00", "500")]
    public void BoundaryOptions_PassValidation(string pollInterval, string batchSize)
    {
        using var provider = Register(("Tickets:Outbox:PollInterval", pollInterval), ("Tickets:Outbox:BatchSize", batchSize))
            .BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<TicketOutboxOptions>>().Value;
        Assert.Equal(TimeSpan.Parse(pollInterval), options.PollInterval);
        Assert.Equal(int.Parse(batchSize), options.BatchSize);
    }

    [Fact]
    public void AppSettings_HaveTheOutboxDefaults()
    {
        var file = Path.Combine(FindRepoRoot(), "src", "Gateway", "appsettings.json");
        var configuration = new ConfigurationBuilder().AddJsonFile(file, optional: false).Build();
        var options = configuration.GetSection(TicketOutboxOptions.SectionName).Get<TicketOutboxOptions>();

        Assert.True(TicketOutboxRelayService.IsEnabled(configuration));
        Assert.NotNull(options);
        Assert.Equal(TimeSpan.FromSeconds(5), options.PollInterval);
        Assert.Equal(50, options.BatchSize);
    }

    [Fact]
    public void GatewayAppFactory_DoesNotRunTheRelay()
    {
        Assert.DoesNotContain(_factory.Services.GetServices<IHostedService>(), service => service is TicketOutboxRelayService);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    [InlineData("00:00:00.999")]
    [InlineData("01:00:00.001")]
    [InlineData("1.00:00:00")]
    public void Startup_InvalidPollInterval_Fails(string value)
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting("Tickets:Outbox:PollInterval", value));

        StartupAssert.Fails(factory);

        var exception = StartupAssert.OptionsValidationFails<TicketOutboxOptions>(
            (services, configuration) => services.AddTickets(configuration),
            [new("Tickets:Outbox:PollInterval", value)]);
        Assert.Contains("Tickets:Outbox:PollInterval must be between 1 second and 1 hour.", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("501")]
    public void Startup_InvalidBatchSize_Fails(string value)
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting("Tickets:Outbox:BatchSize", value));

        StartupAssert.Fails(factory);

        var exception = StartupAssert.OptionsValidationFails<TicketOutboxOptions>(
            (services, configuration) => services.AddTickets(configuration),
            [new("Tickets:Outbox:BatchSize", value)]);
        Assert.Contains("Tickets:Outbox:BatchSize must be between 1 and 500.", exception.Message, StringComparison.Ordinal);
    }

    private static bool IsRelay(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == typeof(TicketOutboxRelayService);

    private static ServiceCollection Register(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTickets(configuration);
        return services;
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SupportPilot.sln")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"No directory from '{AppContext.BaseDirectory}' upwards contains SupportPilot.sln.");
    }
}
