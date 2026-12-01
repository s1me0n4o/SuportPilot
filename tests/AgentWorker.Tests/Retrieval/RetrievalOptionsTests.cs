using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Retrieval;
using SupportPilot.AgentWorker.Tests.Answering;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Tests.Retrieval;

public class RetrievalOptionsTests
{
    public const string SentinelToken = "rag-SENTINEL-service-token-0123456789abcdef";

    private const string SentinelHost = "sentinel-rag-host.example";

    public static TheoryData<string, string?, string> InvalidSettings => new()
    {
        { "Retrieval:BaseUrl", null, "Retrieval:BaseUrl is required." },
        { "Retrieval:BaseUrl", "  ", "Retrieval:BaseUrl is required." },
        { "Retrieval:BaseUrl", "rag/search", "Retrieval:BaseUrl must be an absolute http or https URI." },
        { "Retrieval:BaseUrl", "/search", "Retrieval:BaseUrl must be an absolute http or https URI." },
        { "Retrieval:BaseUrl", $"ftp://{SentinelHost}", "Retrieval:BaseUrl must be an absolute http or https URI." },
        { "Retrieval:BaseUrl", $"http://{SentinelHost}:8010", "Retrieval:BaseUrl must use https unless the host is loopback." },
        { "Retrieval:BaseUrl", "http://10.0.0.5:8010", "Retrieval:BaseUrl must use https unless the host is loopback." },
        { "Retrieval:ServiceToken", null, "Retrieval:ServiceToken is required." },
        { "Retrieval:ServiceToken", "   ", "Retrieval:ServiceToken is required." },
        { "Retrieval:ServiceToken", "SENTINEL-short-token-31-chars-x", "Retrieval:ServiceToken must be at least 32 characters." },
        { "Retrieval:TopK", "0", "Retrieval:TopK must be between 1 and 20." },
        { "Retrieval:TopK", "21", "Retrieval:TopK must be between 1 and 20." },
        { "Retrieval:MinSimilarity", "0", "Retrieval:MinSimilarity must be greater than 0 and at most 1." },
        { "Retrieval:MinSimilarity", "-0.5", "Retrieval:MinSimilarity must be greater than 0 and at most 1." },
        { "Retrieval:MinSimilarity", "1.0001", "Retrieval:MinSimilarity must be greater than 0 and at most 1." },
        { "Retrieval:MinSimilarity", "NaN", "Retrieval:MinSimilarity must be greater than 0 and at most 1." },
        { "Retrieval:RequestTimeout", "00:00:00", "Retrieval:RequestTimeout must be positive." },
        { "Retrieval:RequestTimeout", "-00:00:01", "Retrieval:RequestTimeout must be positive." },
        { "Retrieval:RequestTimeout", "00:01:00", "Retrieval:RequestTimeout must be less than TicketConsumer:HandlerTimeout." },
        { "Retrieval:RequestTimeout", "00:05:00", "Retrieval:RequestTimeout must be less than TicketConsumer:HandlerTimeout." },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public void Validation_FailsOnStart_NamingTheKeyWithoutValues(string key, string? value, string expectedMessage)
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings[key] = value;
        using var provider = BuildProvider(settings);

        var exception = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains(expectedMessage, exception.Failures);
        Assert.Contains(key, exception.Message);
        Assert.DoesNotContain(SentinelToken, exception.Message);
        Assert.DoesNotContain("SENTINEL", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10.0.0.5", exception.Message);
    }

    [Theory]
    [InlineData("Retrieval:BaseUrl", "http://127.0.0.1:8010")]
    [InlineData("Retrieval:BaseUrl", "http://localhost:8010/")]
    [InlineData("Retrieval:BaseUrl", "http://[::1]:8010")]
    [InlineData("Retrieval:BaseUrl", "https://rag.internal.example")]
    [InlineData("Retrieval:BaseUrl", "https://rag.internal.example/api/")]
    [InlineData("Retrieval:ServiceToken", "12345678901234567890123456789012")]
    [InlineData("Retrieval:TopK", "1")]
    [InlineData("Retrieval:TopK", "20")]
    [InlineData("Retrieval:MinSimilarity", "1")]
    [InlineData("Retrieval:MinSimilarity", "0.0001")]
    [InlineData("Retrieval:RequestTimeout", "00:00:59")]
    public void Validation_ValidValues_Pass(string key, string value)
    {
        var settings = ModelOptionsTests.ValidSettings();
        settings[key] = value;
        using var provider = BuildProvider(settings);

        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    [Fact]
    public void Defaults_MatchTheSpec()
    {
        using var provider = BuildProvider(ModelOptionsTests.ValidSettings());

        provider.GetRequiredService<IStartupValidator>().Validate();

        var options = provider.GetRequiredService<IOptions<RetrievalOptions>>().Value;
        Assert.Equal(5, options.TopK);
        Assert.Equal(0.5, options.MinSimilarity);
        Assert.Equal(TimeSpan.FromSeconds(10), options.RequestTimeout);
        Assert.Equal("http://127.0.0.1:8010", options.BaseUrl);
        Assert.Equal(SentinelToken, options.ServiceToken);
    }

    [Fact]
    public void AppSettings_HaveDefaultsButNoTokenAndNoBaseUrlOutsideDevelopment()
    {
        var directory = Path.Combine(RepoRoot.Find(), "src", "AgentWorker");
        var production = new ConfigurationBuilder().AddJsonFile(Path.Combine(directory, "appsettings.json")).Build();
        var development = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory, "appsettings.json"))
            .AddJsonFile(Path.Combine(directory, "appsettings.Development.json"))
            .Build();

        Assert.Equal("5", production["Retrieval:TopK"]);
        Assert.Equal("0.5", production["Retrieval:MinSimilarity"]);
        Assert.Equal("00:00:10", production["Retrieval:RequestTimeout"]);
        Assert.Null(production["Retrieval:BaseUrl"]);
        Assert.Null(production["Retrieval:ServiceToken"]);
        Assert.Equal("http://127.0.0.1:8010", development["Retrieval:BaseUrl"]);
        Assert.Null(development["Retrieval:ServiceToken"]);
        Assert.True(TimeSpan.Parse(development["Retrieval:RequestTimeout"]!) < TimeSpan.Parse(development["TicketConsumer:HandlerTimeout"]!));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8010", "http://127.0.0.1:8010/search")]
    [InlineData("http://127.0.0.1:8010/", "http://127.0.0.1:8010/search")]
    [InlineData("https://rag.internal.example/api", "https://rag.internal.example/api/search")]
    [InlineData("https://rag.internal.example/api/", "https://rag.internal.example/api/search")]
    public void SearchUri_AppendsSearchToTheBase(string baseUrl, string expected)
    {
        Assert.Equal(new Uri(expected), RetrievalOptions.SearchUri(baseUrl));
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
