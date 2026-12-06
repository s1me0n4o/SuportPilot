using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Tests.Retrieval;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Tests.Answering;

public class ModelOptionsTests
{
    private const string SentinelApiKey = "sk-ant-SENTINEL-api-key-9f3c";

    /// <summary>The McpServer's read-only marketplace credential in the valid settings; its password is a sentinel.</summary>
    internal const string SentinelMarketplacePassword = "SENTINEL-marketplace-pw-5d1e";
    internal const string MarketplaceConnectionString =
        "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot_mcp;Password=" + SentinelMarketplacePassword;
    private const string SentinelProvider = "SentinelProvider-77";

    public static TheoryData<string, string?, string> InvalidSettings => new()
    {
        { "Model:Provider", null, "Model:Provider is required." },
        { "Model:Provider", "   ", "Model:Provider is required." },
        { "Model:Provider", SentinelProvider, "Model:Provider must be 'Anthropic'." },
        { "Model:Provider", "OpenAI", "Model:Provider must be 'Anthropic'." },
        { "Model:ModelId", null, "Model:ModelId is required." },
        { "Model:ModelId", "", "Model:ModelId is required." },
        { "Model:ApiKey", null, "Model:ApiKey is required." },
        { "Model:ApiKey", " ", "Model:ApiKey is required." },
        { "Model:MaxOutputTokens", "0", "Model:MaxOutputTokens must be between 1 and 8192." },
        { "Model:MaxOutputTokens", "-5", "Model:MaxOutputTokens must be between 1 and 8192." },
        { "Model:MaxOutputTokens", "8193", "Model:MaxOutputTokens must be between 1 and 8192." },
        { "Model:MaxRetries", "-1", "Model:MaxRetries must be between 0 and 3." },
        { "Model:MaxRetries", "4", "Model:MaxRetries must be between 0 and 3." },
        { "Model:RequestTimeout", "00:00:00", "Model:RequestTimeout must be positive." },
        { "Model:RequestTimeout", "-00:00:01", "Model:RequestTimeout must be positive." },
        { "Model:RequestTimeout", "00:01:00", "Model:RequestTimeout must be less than TicketConsumer:HandlerTimeout." },
        { "Model:RequestTimeout", "00:05:00", "Model:RequestTimeout must be less than TicketConsumer:HandlerTimeout." },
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
        Assert.Contains(key, exception.Message);
        Assert.DoesNotContain(SentinelApiKey, exception.Message);
        Assert.DoesNotContain(SentinelProvider, exception.Message);
        Assert.DoesNotContain("claude-test-model", exception.Message);
    }

    [Theory]
    [InlineData("Anthropic")]
    [InlineData("anthropic")]
    [InlineData("ANTHROPIC")]
    public void Validation_ValidSettings_Pass(string providerName)
    {
        var settings = ValidSettings();
        settings["Model:Provider"] = providerName;
        using var provider = BuildProvider(settings);

        provider.GetRequiredService<IStartupValidator>().Validate();

        var options = provider.GetRequiredService<IOptions<ModelOptions>>().Value;
        Assert.Equal("claude-test-model", options.ModelId);
        Assert.Equal(SentinelApiKey, options.ApiKey);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("8192", 8192)]
    public void Validation_MaxOutputTokensBoundaries_Pass(string value, int expected)
    {
        var settings = ValidSettings();
        settings["Model:MaxOutputTokens"] = value;
        using var provider = BuildProvider(settings);

        provider.GetRequiredService<IStartupValidator>().Validate();

        Assert.Equal(expected, provider.GetRequiredService<IOptions<ModelOptions>>().Value.MaxOutputTokens);
    }

    [Fact]
    public void MaxOutputTokens_DefaultsTo1024()
    {
        var settings = ValidSettings();
        settings.Remove("Model:MaxOutputTokens");
        using var provider = BuildProvider(settings);

        provider.GetRequiredService<IStartupValidator>().Validate();

        Assert.Equal(1024, provider.GetRequiredService<IOptions<ModelOptions>>().Value.MaxOutputTokens);
    }

    [Fact]
    public void MaxRetriesAndRequestTimeout_DefaultToNoRetriesAnd45Seconds()
    {
        var settings = ValidSettings();
        using var provider = BuildProvider(settings);

        provider.GetRequiredService<IStartupValidator>().Validate();

        var options = provider.GetRequiredService<IOptions<ModelOptions>>().Value;
        Assert.Equal(0, options.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(45), options.RequestTimeout);
    }

    [Fact]
    public void MaxRetriesAndRequestTimeout_BindFromConfiguration()
    {
        var settings = ValidSettings();
        settings["Model:MaxRetries"] = "3";
        settings["Model:RequestTimeout"] = "00:00:20";
        using var provider = BuildProvider(settings);

        provider.GetRequiredService<IStartupValidator>().Validate();

        var options = provider.GetRequiredService<IOptions<ModelOptions>>().Value;
        Assert.Equal(3, options.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(20), options.RequestTimeout);
    }

    [Theory]
    [InlineData("00:00:30", "00:00:29", true)]
    [InlineData("00:00:30", "00:00:30", false)]
    [InlineData("00:00:30", "00:00:45", false)]
    [InlineData("00:05:00", "00:02:00", true)]
    public void RequestTimeout_MustBeBelowTheConfiguredHandlerTimeout(string handlerTimeout, string requestTimeout, bool valid)
    {
        var settings = ValidSettings();
        settings["TicketConsumer:HandlerTimeout"] = handlerTimeout;
        settings["Model:RequestTimeout"] = requestTimeout;
        using var provider = BuildProvider(settings);
        var validator = provider.GetRequiredService<IStartupValidator>();

        if (valid)
        {
            validator.Validate();
        }
        else
        {
            var exception = Assert.Throws<OptionsValidationException>(() => validator.Validate());
            Assert.Contains("Model:RequestTimeout must be less than TicketConsumer:HandlerTimeout.", exception.Failures);
        }
    }

    [Fact]
    public void Factory_UnknownProvider_ThrowsNamingKeyWithoutValue()
    {
        var options = new ModelOptions { Provider = SentinelProvider, ModelId = "m", ApiKey = SentinelApiKey };

        var exception = Assert.Throws<InvalidOperationException>(() => ChatClientFactory.Create(options));

        Assert.Contains("Model:Provider", exception.Message);
        Assert.DoesNotContain(SentinelProvider, exception.Message);
        Assert.DoesNotContain(SentinelApiKey, exception.Message);
    }

    [Fact]
    public void AppSettings_SetProviderAndModelButNoApiKey()
    {
        var directory = Path.Combine(RepoRoot.Find(), "src", "AgentWorker");
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory, "appsettings.json"))
            .AddJsonFile(Path.Combine(directory, "appsettings.Development.json"))
            .Build();

        Assert.Equal("Anthropic", configuration["Model:Provider"]);
        Assert.Equal("claude-sonnet-5-5", configuration["Model:ModelId"]);
        Assert.Equal("1024", configuration["Model:MaxOutputTokens"]);
        Assert.Equal("0", configuration["Model:MaxRetries"]);
        Assert.True(TimeSpan.Parse(configuration["Model:RequestTimeout"]!) < TimeSpan.Parse(configuration["TicketConsumer:HandlerTimeout"]!));
        Assert.Null(configuration["Model:ApiKey"]);
    }

    internal static Dictionary<string, string?> ValidSettings() => new()
    {
        ["Model:Provider"] = "Anthropic",
        ["Model:ModelId"] = "claude-test-model",
        ["Model:ApiKey"] = SentinelApiKey,
        ["Model:MaxOutputTokens"] = "512",
        ["McpServer:Command"] = "dotnet",
        ["McpServer:MarketplaceConnectionString"] = MarketplaceConnectionString,
        ["Retrieval:BaseUrl"] = "http://127.0.0.1:8010",
        ["Retrieval:ServiceToken"] = RetrievalOptionsTests.SentinelToken,
    };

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
