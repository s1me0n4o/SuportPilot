using Microsoft.Extensions.Configuration;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

public class RabbitMqConnectorTests
{
    private const string Secret = "hunter2";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ConnectAsync_MissingConnectionString_ThrowsBeforeConnecting(string? value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:RabbitMq"] = value,
                ["ConnectionStrings:Postgres"] = "Password=" + Secret,
            })
            .Build();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new RabbitMqConnector(configuration).ConnectAsync(TestContext.Current.CancellationToken));

        Assert.Contains("ConnectionStrings:RabbitMq", exception.Message);
        Assert.DoesNotContain(Secret, exception.Message);
        Assert.Equal(RabbitMqConnector.MissingConnectionStringMessage, exception.Message);
    }
}
