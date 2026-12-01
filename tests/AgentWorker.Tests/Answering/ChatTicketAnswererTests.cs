using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Answering;

public class ChatTicketAnswererTests
{
    private static readonly TicketSubmitted Ticket = new(
        Guid.Parse("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"),
        "acme",
        "user-42",
        "Order not delivered",
        "My order #42 never arrived.",
        new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

    private static readonly ModelOptions Options = new()
    {
        Provider = "Anthropic",
        ModelId = "claude-test-model",
        ApiKey = "unused",
        MaxOutputTokens = 321,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Answer_SendsSystemAndUserMessageWithOptions()
    {
        var client = new FakeChatClient();

        await CreateAnswerer(client).AnswerAsync(Ticket, Ct);

        var call = Assert.Single(client.Calls);
        Assert.Equal(2, call.Messages.Count);
        Assert.Equal(ChatRole.System, call.Messages[0].Role);
        Assert.Equal(TicketPrompt.SystemPrompt, call.Messages[0].Text);
        Assert.Equal(ChatRole.User, call.Messages[1].Role);
        Assert.Equal(TicketPrompt.BuildUserMessage(Ticket), call.Messages[1].Text);
        Assert.NotNull(call.Options);
        Assert.Equal("claude-test-model", call.Options.ModelId);
        Assert.Equal(321, call.Options.MaxOutputTokens);
        Assert.Equal(Ct, call.Token);
    }

    [Fact]
    public async Task Answer_ReturnsTrimmedText()
    {
        var client = new FakeChatClient { ResponseText = "  \n Your order ships tomorrow.\n\n " };

        var answer = await CreateAnswerer(client).AnswerAsync(Ticket, Ct);

        Assert.Equal("Your order ships tomorrow.", answer);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n")]
    public async Task Answer_EmptyResponse_Throws(string text)
    {
        var client = new FakeChatClient { ResponseText = text };

        await Assert.ThrowsAsync<EmptyModelAnswerException>(() => CreateAnswerer(client).AnswerAsync(Ticket, Ct));
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Answer_ClientThrows_Propagates()
    {
        var expected = new HttpRequestException("provider down");
        var client = new FakeChatClient { Throw = expected };

        var actual = await Assert.ThrowsAsync<HttpRequestException>(() => CreateAnswerer(client).AnswerAsync(Ticket, Ct));

        Assert.Same(expected, actual);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Answer_Cancelled_ThrowsOperationCanceled()
    {
        var client = new FakeChatClient { WaitUntilCancelled = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateAnswerer(client).AnswerAsync(Ticket, cts.Token).WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(cts.Token, Assert.Single(client.Calls).Token);
    }

    private static ChatTicketAnswerer CreateAnswerer(IChatClient client) =>
        new(client, Microsoft.Extensions.Options.Options.Create(Options));
}
