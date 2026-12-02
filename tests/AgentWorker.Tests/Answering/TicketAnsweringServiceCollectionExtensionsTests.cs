using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Guardrails;
using SupportPilot.AgentWorker.Retrieval;
using SupportPilot.AgentWorker.Tests.Retrieval;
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
        Assert.IsType<AgentTicketAnswerer>(provider.GetRequiredService<ITicketAnswerer>());
        Assert.IsType<McpToolSessionFactory>(provider.GetRequiredService<IToolSessionFactory>());
        Assert.IsType<McpServerProcessLauncher>(provider.GetRequiredService<IMcpServerProcessLauncher>());
        Assert.IsType<PostgresTicketAnswerStore>(provider.GetRequiredService<ITicketAnswerStore>());
        Assert.IsType<RagPolicySearchClient>(provider.GetRequiredService<IPolicySearchClient>());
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
    public void PromptInjectionScreen_IsThePatternScreen_AndTheAnswererBuilds()
    {
        using var provider = BuildProvider(ModelOptionsTests.ValidSettings());

        var screen = provider.GetRequiredService<IPromptInjectionScreen>();

        Assert.IsType<PatternPromptInjectionScreen>(screen);
        Assert.Same(screen, provider.GetRequiredService<IPromptInjectionScreen>());
        Assert.Single(provider.GetServices<IPromptInjectionScreen>());
        Assert.NotNull(provider.GetRequiredService<AgentTicketAnswerer>());
    }

    [Fact]
    public void AgentRunner_IsTheAnswererInstance()
    {
        using var provider = BuildProvider(ModelOptionsTests.ValidSettings());

        var runner = provider.GetRequiredService<IAgentRunner>();

        Assert.IsType<AgentTicketAnswerer>(runner);
        Assert.Same(runner, provider.GetRequiredService<ITicketAnswerer>());
        Assert.Same(runner, provider.GetRequiredService<IAgentRunner>());
        Assert.Single(provider.GetServices<ITicketAnswerer>());
        Assert.Single(provider.GetServices<IAgentRunner>());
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

    [Fact]
    public async Task Host_StartsWithoutLaunchingAnyProcess()
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings["ConnectionStrings:Postgres"] = UnreachablePostgres;
        settings["ConnectionStrings:RabbitMq"] = UnreachableRabbitMq;
        settings["McpServer:Command"] = $"supportpilot-missing-command-{Guid.NewGuid():N}";
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddTicketConsumer(builder.Configuration);
        builder.Services.AddTicketAnswering(builder.Configuration);
        // The consumer would try to reach RabbitMQ; this test is about the answering services only.
        builder.Services.RemoveAll<IHostedService>();
        var launcher = new CountingLauncher();
        builder.Services.Replace(ServiceDescriptor.Singleton<IMcpServerProcessLauncher>(launcher));
        using var host = builder.Build();

        await host.StartAsync(TestContext.Current.CancellationToken);
        Assert.IsType<AgentTicketAnswerer>(host.Services.GetRequiredService<ITicketAnswerer>());
        Assert.IsType<McpToolSessionFactory>(host.Services.GetRequiredService<IToolSessionFactory>());
        Assert.IsType<AnsweringTicketHandler>(host.Services.GetRequiredService<ITicketHandler>());
        await host.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, launcher.Starts);
    }

    [Fact]
    public void Host_WithoutRetrievalSettings_FailsAtStartupNamingKeys()
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings.Remove("Retrieval:BaseUrl");
        settings.Remove("Retrieval:ServiceToken");
        using var provider = BuildProvider(settings);

        var exception = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IStartupValidator>().Validate());

        Assert.Contains("Retrieval:BaseUrl is required.", exception.Failures);
        Assert.Contains("Retrieval:ServiceToken is required.", exception.Failures);
    }

    [Fact]
    public async Task Host_WithValidRetrievalSettings_StartsWithoutCallingTheRagService()
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings["ConnectionStrings:Postgres"] = UnreachablePostgres;
        // Port 1 on loopback: any request would fail, and none may be sent while the host starts.
        settings["Retrieval:BaseUrl"] = "http://127.0.0.1:1";
        settings["Retrieval:ServiceToken"] = RetrievalOptionsTests.SentinelToken;
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddTicketConsumer(builder.Configuration);
        builder.Services.AddTicketAnswering(builder.Configuration);
        builder.Services.RemoveAll<IHostedService>();
        using var host = builder.Build();

        await host.StartAsync(TestContext.Current.CancellationToken);
        Assert.IsType<AgentTicketAnswerer>(host.Services.GetRequiredService<ITicketAnswerer>());
        Assert.IsType<RagPolicySearchClient>(host.Services.GetRequiredService<IPolicySearchClient>());
        await host.StopAsync(TestContext.Current.CancellationToken);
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

    private sealed class CountingLauncher : IMcpServerProcessLauncher
    {
        public int Starts { get; private set; }

        public IMcpServerProcess Start(AgentTicketContext context)
        {
            Starts++;
            throw new InvalidOperationException("No process may start while the host starts.");
        }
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
