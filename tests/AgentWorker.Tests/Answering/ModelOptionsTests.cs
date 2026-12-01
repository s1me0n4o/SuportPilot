using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Answering;

namespace SupportPilot.AgentWorker.Tests.Answering;

public class ModelOptionsTests
{
    private const string SentinelApiKey = "sk-ant-SENTINEL-api-key-9f3c";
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
        Assert.Null(configuration["Model:ApiKey"]);
    }

    internal static Dictionary<string, string?> ValidSettings() => new()
    {
        ["Model:Provider"] = "Anthropic",
        ["Model:ModelId"] = "claude-test-model",
        ["Model:ApiKey"] = SentinelApiKey,
        ["Model:MaxOutputTokens"] = "512",
    };

    private static ServiceProvider BuildProvider(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketAnswering(configuration);
        return services.BuildServiceProvider();
    }
}
