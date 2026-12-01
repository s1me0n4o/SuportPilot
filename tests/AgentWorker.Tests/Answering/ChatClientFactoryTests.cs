using Microsoft.Extensions.AI;
using SupportPilot.AgentWorker.Answering;

namespace SupportPilot.AgentWorker.Tests.Answering;

public class ChatClientFactoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void AnthropicClient_DefaultsToNoRetriesAndTheDefaultRequestTimeout()
    {
        var client = ChatClientFactory.CreateAnthropicClient(Options());

        Assert.Equal(0, client.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(45), client.Timeout);
    }

    [Fact]
    public void AnthropicClient_UsesTheConfiguredRetriesAndTimeout()
    {
        var options = Options();
        options.MaxRetries = 2;
        options.RequestTimeout = TimeSpan.FromSeconds(12);

        var client = ChatClientFactory.CreateAnthropicClient(options);

        Assert.Equal(2, client.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(12), client.Timeout);
    }

    [Fact]
    public async Task ChatClient_ServerError_MakesExactlyOneRequest()
    {
        var handler = new FakeModelHttpHandler { StatusCode = System.Net.HttpStatusCode.InternalServerError };
        using var chatClient = ChatClientFactory.Create(Options(), handler.CreateClient());

        await Assert.ThrowsAnyAsync<Exception>(() => chatClient.GetResponseAsync("hello", cancellationToken: Ct));

        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task ChatClient_ConfiguredRetries_AreTheOnlySdkRetries()
    {
        // Proves the setting reaches the SDK: one configured retry means exactly two requests.
        var handler = new FakeModelHttpHandler { StatusCode = System.Net.HttpStatusCode.InternalServerError };
        var options = Options();
        options.MaxRetries = 1;
        using var chatClient = ChatClientFactory.Create(options, handler.CreateClient());

        await Assert.ThrowsAnyAsync<Exception>(() =>
            chatClient.GetResponseAsync("hello", cancellationToken: Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task ChatClient_SlowRequest_TimesOutAfterTheConfiguredTimeoutWithoutRetrying()
    {
        var handler = new FakeModelHttpHandler { WaitUntilCancelled = true };
        var options = Options();
        options.RequestTimeout = TimeSpan.FromMilliseconds(200);
        using var chatClient = ChatClientFactory.Create(options, handler.CreateClient());

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            chatClient.GetResponseAsync("hello", cancellationToken: Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.False(Ct.IsCancellationRequested);
        Assert.Equal(1, handler.Requests);
    }

    private static ModelOptions Options() => new()
    {
        Provider = "Anthropic",
        ModelId = "claude-test-model",
        ApiKey = "sk-ant-fake",
        MaxOutputTokens = 64,
    };
}
