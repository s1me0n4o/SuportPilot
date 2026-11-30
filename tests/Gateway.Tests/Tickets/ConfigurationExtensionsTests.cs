using Microsoft.Extensions.Configuration;
using SupportPilot.Gateway.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

public class ConfigurationExtensionsTests
{
    private const string Secret = "Password=hunter2";

    [Fact]
    public void GetRequiredConnectionString_Configured_ReturnsValue()
    {
        var configuration = Build(("ConnectionStrings:Postgres", "Host=db;" + Secret));

        Assert.Equal("Host=db;" + Secret, configuration.GetRequiredConnectionString("Postgres"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GetRequiredConnectionString_MissingOrBlank_ThrowsNamingKey(string? value)
    {
        var configuration = Build(("ConnectionStrings:Postgres", value), ("ConnectionStrings:RabbitMq", "amqp://u:" + Secret + "@h/"));

        var exception = Assert.Throws<InvalidOperationException>(() => configuration.GetRequiredConnectionString("Postgres"));

        Assert.Contains("ConnectionStrings:Postgres", exception.Message);
        Assert.DoesNotContain(Secret, exception.Message);
    }

    private static IConfiguration Build(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();
}
