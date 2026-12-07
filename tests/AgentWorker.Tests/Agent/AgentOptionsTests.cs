using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Tests.Answering;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Tests.Agent;

public class AgentOptionsTests
{
    public static TheoryData<string, string?, string> InvalidSettings => new()
    {
        { "McpServer:Command", null, "McpServer:Command is required." },
        { "McpServer:Command", "  ", "McpServer:Command is required." },
        { "McpServer:Command", "cmd.exe", "McpServer:Command must not be a shell." },
        { "McpServer:Command", "CMD", "McpServer:Command must not be a shell." },
        { "McpServer:Command", @"C:\Windows\System32\cmd.exe", "McpServer:Command must not be a shell." },
        { "McpServer:Command", "powershell", "McpServer:Command must not be a shell." },
        { "McpServer:Command", "pwsh.exe", "McpServer:Command must not be a shell." },
        { "McpServer:Command", "/bin/sh", "McpServer:Command must not be a shell." },
        { "McpServer:Command", "bash", "McpServer:Command must not be a shell." },
        { "McpServer:Command", "/usr/bin/zsh", "McpServer:Command must not be a shell." },
        { "McpServer:Arguments:0", "--Ticket:TenantId", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "--ticket:RequesterId=usr-2002", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "/Ticket:TenantId", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "Ticket:TenantId=other", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "ticket:tenantid=other", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "  TICKET:RequesterId=usr-9", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "Ticket__TenantId=other", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "ticket__RequesterId=usr-9", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "Ticket=x", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "--Ticket__TenantId=other", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "/Ticket__TenantId=other", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "--Ticket=x", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "--ticket", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "/Ticket", "McpServer:Arguments must not set the ticket context." },
        { "McpServer:Arguments:0", "--ConnectionStrings:Marketplace=Host=evil", "McpServer:Arguments must not set a connection string." },
        { "McpServer:Arguments:0", "--connectionstrings:Postgres", "McpServer:Arguments must not set a connection string." },
        { "McpServer:Arguments:0", "  --ConnectionStrings__Marketplace", "McpServer:Arguments must not set a connection string." },
        { "McpServer:Arguments:0", "/ConnectionStrings:Marketplace", "McpServer:Arguments must not set a connection string." },
        { "McpServer:Arguments:0", "ConnectionStrings:Marketplace=Host=evil", "McpServer:Arguments must not set a connection string." },
        { "McpServer:Arguments:0", "connectionstrings:postgres=Host=evil", "McpServer:Arguments must not set a connection string." },
        { "McpServer:Arguments:0", "  CONNECTIONSTRINGS:Marketplace=Host=evil", "McpServer:Arguments must not set a connection string." },
        { "McpServer:Arguments:0", "ConnectionStrings__Marketplace=Host=evil", "McpServer:Arguments must not set a connection string." },
        { "McpServer:Arguments:0", "connectionStrings__Postgres=Host=evil", "McpServer:Arguments must not set a connection string." },
        { "McpServer:Arguments:0", "ConnectionStrings=Host=evil", "McpServer:Arguments must not set a connection string." },
        { "McpServer:MarketplaceConnectionString", null, "McpServer:MarketplaceConnectionString is required." },
        { "McpServer:MarketplaceConnectionString", " ", "McpServer:MarketplaceConnectionString is required." },
        { "McpServer:MarketplaceConnectionString", "Hots=db;Password=SENTINEL-bad-pw", "McpServer:MarketplaceConnectionString must be a valid PostgreSQL connection string." },
        { "McpServer:MarketplaceConnectionString", "Host=db;Port=SENTINEL-port", "McpServer:MarketplaceConnectionString must be a valid PostgreSQL connection string." },
        { "McpServer:MarketplaceConnectionString", "SENTINEL-no-pairs", "McpServer:MarketplaceConnectionString must be a valid PostgreSQL connection string." },
        { "Agent:MaxSteps", "0", "Agent:MaxSteps must be between 1 and 20." },
        { "Agent:MaxSteps", "21", "Agent:MaxSteps must be between 1 and 20." },
        { "Agent:MaxToolCalls", "-1", "Agent:MaxToolCalls must be between 0 and 50." },
        { "Agent:MaxToolCalls", "51", "Agent:MaxToolCalls must be between 0 and 50." },
        { "Agent:MaxTokensPerTicket", "999", "Agent:MaxTokensPerTicket must be between 1000 and 1000000." },
        { "Agent:MaxTokensPerTicket", "1000001", "Agent:MaxTokensPerTicket must be between 1000 and 1000000." },
        { "Agent:ToolCallTimeout", "00:00:00", "Agent:ToolCallTimeout must be positive." },
        { "Agent:ToolCallTimeout", "-00:00:01", "Agent:ToolCallTimeout must be positive." },
        { "Agent:ToolCallTimeout", "00:03:00", "Agent:ToolCallTimeout must be less than TicketConsumer:HandlerTimeout." },
        { "Agent:ToolCallTimeout", "00:10:00", "Agent:ToolCallTimeout must be less than TicketConsumer:HandlerTimeout." },
        { "Agent:McpStartupTimeout", "00:00:00", "Agent:McpStartupTimeout must be positive." },
        { "Agent:McpStartupTimeout", "-00:00:05", "Agent:McpStartupTimeout must be positive." },
        { "Agent:McpStartupTimeout", "00:03:00", "Agent:McpStartupTimeout must be less than TicketConsumer:HandlerTimeout." },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public void Validation_FailsOnStart_NamingTheKeyWithoutValues(string key, string? value, string expectedMessage)
    {
        var settings = ValidSettings();
        settings[key] = value;
        using var provider = BuildProvider(settings);

        var exception = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains(expectedMessage, exception.Failures);
        Assert.Contains(key.Split(':')[0] + ":" + key.Split(':')[1], exception.Message);
        // Numbers like "0" occur in the range text itself; the command and argument values must never appear.
        if (key.StartsWith("McpServer:", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(value))
        {
            Assert.DoesNotContain(value, exception.Message);
        }
    }

    [Theory]
    [InlineData("Agent:MaxSteps", "1")]
    [InlineData("Agent:MaxSteps", "20")]
    [InlineData("Agent:MaxToolCalls", "0")]
    [InlineData("Agent:MaxToolCalls", "50")]
    [InlineData("Agent:MaxTokensPerTicket", "1000")]
    [InlineData("Agent:MaxTokensPerTicket", "1000000")]
    [InlineData("Agent:ToolCallTimeout", "00:02:59")]
    [InlineData("Agent:McpStartupTimeout", "00:02:59")]
    [InlineData("McpServer:Command", "dotnet")]
    [InlineData("McpServer:Command", @"C:\Program Files\SupportPilot\McpServer.exe")]
    [InlineData("McpServer:Command", "/usr/local/bin/mcpserver")]
    [InlineData("McpServer:Command", "bashful-server")]
    [InlineData("McpServer:Arguments:0", "McpServer.dll")]
    [InlineData("McpServer:Arguments:0", "--Logging:LogLevel:Default=Warning")]
    [InlineData("McpServer:Arguments:0", "--Connection-timeout")]
    [InlineData("McpServer:Arguments:0", "ConnectionStrings.json")]
    [InlineData("McpServer:Arguments:0", "--Logging:Category=ConnectionStrings:Marketplace")]
    [InlineData("McpServer:Arguments:0", "SampleConnectionStrings:Marketplace=docs")]
    [InlineData("McpServer:Arguments:0", "Tickets.json")]
    [InlineData("McpServer:Arguments:0", "--TicketsPath=x")]
    [InlineData("McpServer:Arguments:0", "TicketArchive:Path=x")]
    [InlineData("McpServer:Arguments:0", "--Logging:Category=Ticket:TenantId")]
    [InlineData("McpServer:Arguments:0", "SampleTicket:TenantId=docs")]
    [InlineData("McpServer:Arguments:0", "TicketContext:TenantId=x")]
    [InlineData("McpServer:MarketplaceConnectionString", "Host=db.internal;Username=mcp_reader")]
    public void Validation_ValidValues_Pass(string key, string value)
    {
        var settings = ValidSettings();
        settings[key] = value;
        using var provider = BuildProvider(settings);

        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    [Theory]
    [InlineData("Ticket:TenantId=other")]
    [InlineData("--Ticket__TenantId=other")]
    public void Validation_TicketContextAfterTheDll_FailsOnStart(string argument)
    {
        var settings = ValidSettings();
        settings["McpServer:Arguments:0"] = "McpServer.dll";
        settings["McpServer:Arguments:1"] = argument;
        using var provider = BuildProvider(settings);

        var exception = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains("McpServer:Arguments must not set the ticket context.", exception.Failures);
        Assert.DoesNotContain(argument, exception.Message);
    }

    [Fact]
    public void Defaults_MatchTheSpec()
    {
        using var provider = BuildProvider(ValidSettings());

        provider.GetRequiredService<IStartupValidator>().Validate();

        var options = provider.GetRequiredService<IOptions<AgentOptions>>().Value;
        Assert.Equal(6, options.MaxSteps);
        Assert.Equal(8, options.MaxToolCalls);
        Assert.Equal(40000, options.MaxTokensPerTicket);
        Assert.Equal(TimeSpan.FromSeconds(15), options.ToolCallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(20), options.McpStartupTimeout);
        Assert.Null(provider.GetRequiredService<IOptions<McpServerLaunchOptions>>().Value.Arguments);
    }

    [Fact]
    public void AppSettings_DefaultsPlusACommand_StartCleanly()
    {
        var directory = Path.Combine(RepoRoot.Find(), "src", "AgentWorker");
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory, "appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Model:ApiKey"] = "sk-ant-fake",
                ["McpServer:Command"] = "dotnet",
                ["McpServer:MarketplaceConnectionString"] = ModelOptionsTests.MarketplaceConnectionString,
                ["Retrieval:BaseUrl"] = "https://rag.internal.example",
                ["Retrieval:ServiceToken"] = new string('t', 32),
            })
            .Build();
        using var provider = BuildProvider(configuration);

        provider.GetRequiredService<IStartupValidator>().Validate();

        var options = provider.GetRequiredService<IOptions<AgentOptions>>().Value;
        Assert.Equal(6, options.MaxSteps);
        Assert.Equal(8, options.MaxToolCalls);
        Assert.Equal(40000, options.MaxTokensPerTicket);
        Assert.Equal(TimeSpan.FromSeconds(15), options.ToolCallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(20), options.McpStartupTimeout);
        Assert.Equal(TimeSpan.FromMinutes(3), provider.GetRequiredService<IOptions<TicketConsumerOptions>>().Value.HandlerTimeout);
    }

    [Fact]
    public void AppSettings_HaveNoCommandOutsideDevelopment()
    {
        var directory = Path.Combine(RepoRoot.Find(), "src", "AgentWorker");
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory, "appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Model:ApiKey"] = "sk-ant-fake",
                // Retrieval has no production BaseUrl or token either; set them so the only failure is the missing command.
                ["Retrieval:BaseUrl"] = "https://rag.internal.example",
                ["Retrieval:ServiceToken"] = new string('t', 32),
            })
            .Build();
        using var provider = BuildProvider(configuration);

        var exception = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains("McpServer:Command is required.", exception.Failures);
        // Nor is there a marketplace credential: it is set per deployment, never in appsettings.json.
        Assert.Contains("McpServer:MarketplaceConnectionString is required.", exception.Failures);
    }

    [Fact]
    public void AppSettingsDevelopment_LaunchesTheBuiltMcpServerDll()
    {
        var directory = Path.Combine(RepoRoot.Find(), "src", "AgentWorker");
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory, "appsettings.json"))
            .AddJsonFile(Path.Combine(directory, "appsettings.Development.json"))
            .Build();

        Assert.Equal("dotnet", configuration["McpServer:Command"]);
        var dll = configuration["McpServer:Arguments:0"];
        Assert.Equal("../McpServer/bin/Debug/net9.0/McpServer.dll", dll);
        Assert.Null(configuration["McpServer:Arguments:1"]);
        // Development hands the compose dev credentials, the worker's own, to the McpServer; only Development may.
        Assert.Equal(configuration["ConnectionStrings:Postgres"], configuration["McpServer:MarketplaceConnectionString"]);
        // McpServer.csproj sets no AssemblyName, so its output assembly is McpServer.dll.
        var project = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "McpServer", "McpServer.csproj"));
        Assert.DoesNotContain("<AssemblyName>", project);
        Assert.Contains("<TargetFramework>net9.0</TargetFramework>", File.ReadAllText(Path.Combine(RepoRoot.Find(), "Directory.Build.props")));
    }

    private const string WorkerPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=SENTINEL-worker-pw";
    private const string SameUserMarketplace = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=SENTINEL-other-pw";
    private const string SameUserMessage =
        "McpServer:MarketplaceConnectionString must use another database user than ConnectionStrings:Postgres outside Development.";

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData(null)]
    public void MarketplaceConnectionString_WorkersOwnUserOutsideDevelopment_Fails(string? environment)
    {
        var settings = ValidSettings();
        settings["ConnectionStrings:Postgres"] = WorkerPostgres;
        settings["McpServer:MarketplaceConnectionString"] = SameUserMarketplace;
        using var provider = BuildProvider(settings, environment);

        var exception = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains(SameUserMessage, exception.Failures);
        Assert.DoesNotContain("supportpilot", exception.Message);
        Assert.DoesNotContain("SENTINEL", exception.Message);
        Assert.DoesNotContain("localhost", exception.Message);
    }

    [Theory]
    // Synonyms of Username are parsed: the user, not the text, is compared.
    [InlineData("Host=other;User ID=supportpilot;Password=x")]
    // Neither string names a user: both log in as the same default user.
    [InlineData("Host=localhost;Password=x")]
    public void MarketplaceConnectionString_SameUserWrittenDifferently_FailsOutsideDevelopment(string marketplace)
    {
        var settings = ValidSettings();
        settings["ConnectionStrings:Postgres"] = marketplace.Contains("User ID", StringComparison.Ordinal) ? WorkerPostgres : "Host=localhost;Password=y";
        settings["McpServer:MarketplaceConnectionString"] = marketplace;
        using var provider = BuildProvider(settings, "Production");

        var exception = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains(SameUserMessage, exception.Failures);
    }

    [Theory]
    [InlineData("Production", "Host=localhost;Username=supportpilot_mcp;Password=x")]
    // Compared ordinally: another case is another PostgreSQL role.
    [InlineData("Production", "Host=localhost;Username=SupportPilot;Password=x")]
    [InlineData("Development", SameUserMarketplace)]
    public void MarketplaceConnectionString_OtherUserOrDevelopment_Passes(string environment, string marketplace)
    {
        var settings = ValidSettings();
        settings["ConnectionStrings:Postgres"] = WorkerPostgres;
        settings["McpServer:MarketplaceConnectionString"] = marketplace;
        using var provider = BuildProvider(settings, environment);

        provider.GetRequiredService<IStartupValidator>().Validate();

        Assert.Equal(marketplace, provider.GetRequiredService<IOptions<McpServerLaunchOptions>>().Value.MarketplaceConnectionString);
    }

    [Fact]
    public void MarketplaceConnectionString_DevelopmentStillNeedsAValidValue()
    {
        var settings = ValidSettings();
        settings["McpServer:MarketplaceConnectionString"] = null;
        using var provider = BuildProvider(settings, "Development");

        var exception = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains("McpServer:MarketplaceConnectionString is required.", exception.Failures);
    }

    internal static Dictionary<string, string?> ValidSettings()
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings["TicketConsumer:HandlerTimeout"] = "00:03:00";
        return settings;
    }

    internal static ServiceProvider BuildProvider(Dictionary<string, string?> settings) =>
        BuildProvider(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

    private static ServiceProvider BuildProvider(Dictionary<string, string?> settings, string? environment)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return BuildProvider(configuration, environment is null ? null : new HostingEnvironment { EnvironmentName = environment });
    }

    private static ServiceProvider BuildProvider(IConfiguration configuration, IHostEnvironment? environment = null)
    {
        var services = new ServiceCollection();
        if (environment is not null)
        {
            services.AddSingleton(environment);
        }

        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddTicketConsumer(configuration);
        services.AddTicketAnswering(configuration);
        return services.BuildServiceProvider();
    }
}
