using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Tests.Answering;

public class TicketAnsweringServiceCollectionExtensionsTests
{
    // Unreachable endpoints: resolving must not try them.
    private const string UnreachablePostgres = "Host=127.0.0.1;Port=1;Database=x;Username=u;Password=p;Timeout=1";
    private const string UnreachableRabbitMq = "amqp://u:p@127.0.0.1:1/";

    [Fact]
    public void Services_ResolveWithoutConnecting()
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings["ConnectionStrings:Postgres"] = UnreachablePostgres;
        settings["ConnectionStrings:RabbitMq"] = UnreachableRabbitMq;
        using var provider = BuildProvider(settings);

        provider.GetRequiredService<Microsoft.Extensions.Options.IStartupValidator>().Validate();
        Assert.IsType<AnsweringTicketHandler>(provider.GetRequiredService<ITicketHandler>());
        Assert.IsType<AnsweringTicketHandler>(Assert.Single(provider.GetServices<ITicketHandler>()));
        Assert.IsType<ChatTicketAnswerer>(provider.GetRequiredService<ITicketAnswerer>());
        Assert.IsType<PostgresTicketAnswerStore>(provider.GetRequiredService<ITicketAnswerStore>());
        Assert.NotNull(provider.GetRequiredService<NpgsqlDataSource>());
        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
        Assert.NotNull(provider.GetRequiredService<TicketDeliveryHandler>());
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is RabbitMqTicketConsumer);

        var chatClient = provider.GetRequiredService<IChatClient>();
        Assert.NotNull(chatClient);
        var metadata = chatClient.GetService<ChatClientMetadata>();
        Assert.NotNull(metadata);
        Assert.Equal("claude-test-model", metadata.DefaultModelId);
    }

    [Fact]
    public void Services_AnsweringRegisteredBeforeConsumer_StillResolveAnsweringHandler()
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings["ConnectionStrings:Postgres"] = UnreachablePostgres;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketAnswering(configuration);
        services.AddTicketConsumer(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<AnsweringTicketHandler>(provider.GetRequiredService<ITicketHandler>());
    }

    [Fact]
    public void Services_KeepAnExistingTimeProvider()
    {
        var settings = ModelOptionsTests.ValidSettings();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var custom = new FixedTimeProvider(DateTimeOffset.UnixEpoch);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(custom);
        services.AddTicketAnswering(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Same(custom, provider.GetRequiredService<TimeProvider>());
    }

    [Fact]
    public void ChatClient_CanBeReplacedByTests()
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings["ConnectionStrings:Postgres"] = UnreachablePostgres;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var fake = new FakeChatClient();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketConsumer(configuration);
        services.AddTicketAnswering(configuration);
        services.AddSingleton<IChatClient>(fake);
        using var provider = services.BuildServiceProvider();

        Assert.Same(fake, provider.GetRequiredService<IChatClient>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void MissingPostgres_FailsNamingKey(string? connectionString)
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings["ConnectionStrings:Postgres"] = connectionString;
        using var provider = BuildProvider(settings);

        // Registration and the model client do not need the connection string.
        Assert.NotNull(provider.GetRequiredService<IChatClient>());
        var exception = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<NpgsqlDataSource>());

        Assert.Equal("The connection string 'ConnectionStrings:Postgres' is not configured.", exception.Message);
    }

    private static ServiceProvider BuildProvider(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketConsumer(configuration);
        services.AddTicketAnswering(configuration);
        return services.BuildServiceProvider();
    }
}
