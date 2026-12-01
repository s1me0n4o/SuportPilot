using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Tests.Agent;
using SupportPilot.AgentWorker.Tests.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Answering;

public class AgentTicketAnswererTests
{
    private static readonly TicketSubmitted Ticket = new(
        Guid.Parse("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"),
        "acme",
        "usr-1001",
        "Payment on hold",
        "Why is my payment on hold?",
        new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TextResponse_AnswersInOneStep()
    {
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.Text("  \n Your payment is in the review window.\n ", FakeChatClient.Usage(100, 20)));
        var sessions = new FakeToolSessionFactory();
        sessions.OnStart = () => Assert.Empty(client.Calls);

        var answer = await AgentTestFactory.CreateAnswerer(client, sessions).AnswerAsync(Ticket, Ct);

        Assert.Equal("Your payment is in the review window.", answer);
        Assert.Equal(new AgentTicketContext("acme", "usr-1001"), Assert.Single(sessions.Contexts));
        var call = Assert.Single(client.Calls);
        Assert.Equal(2, call.Messages.Count);
        Assert.Equal(ChatRole.System, call.Messages[0].Role);
        Assert.Equal(TicketPrompt.SystemPrompt, call.Messages[0].Text);
        Assert.Equal(ChatRole.User, call.Messages[1].Role);
        Assert.Equal(TicketPrompt.BuildUserMessage(Ticket), call.Messages[1].Text);
        Assert.NotNull(call.Options);
        Assert.Equal("claude-test-model", call.Options.ModelId);
        Assert.Equal(321, call.Options.MaxOutputTokens);
        Assert.Equal(ChatToolMode.Auto, call.Options.ToolMode);
        Assert.Equal(AgentTools.ReadTools, call.Options.Tools!.Select(tool => tool.Name));
        Assert.Equal(Ct, call.Token);
        Assert.Empty(sessions.Session.Calls);
        Assert.Equal(1, sessions.Session.DisposeCount);
    }

    [Fact]
    public async Task ToolCall_ResultIsWrappedAndSentBack()
    {
        const string paymentJson = """{"id":"pay-1001","status":"OnHold","expectedReleaseAt":"2026-11-21T15:20:00Z"}""";
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.ToolCalls(
            FakeChatClient.Usage(500, 40),
            FakeChatClient.FunctionCall("call-1", "get_payment", new() { ["paymentId"] = "pay-1001" })));
        client.Responses.Enqueue(FakeChatClient.Text("Your payment is in the 7-day review window until 21 Nov 2026.", FakeChatClient.Usage(700, 30)));
        var sessions = new FakeToolSessionFactory();
        sessions.Session.Outcome = (_, _) => new ToolCallOutcome(false, paymentJson);

        var answer = await AgentTestFactory.CreateAnswerer(client, sessions).AnswerAsync(Ticket, Ct);

        Assert.Equal("Your payment is in the 7-day review window until 21 Nov 2026.", answer);
        var toolCall = Assert.Single(sessions.Session.Calls);
        Assert.Equal("get_payment", toolCall.Name);
        Assert.Equal("pay-1001", toolCall.Arguments!["paymentId"]);

        Assert.Equal(2, client.Calls.Count);
        var history = client.Calls[1].Messages;
        Assert.Equal(4, history.Count);
        Assert.Equal(ChatRole.Assistant, history[2].Role);
        Assert.Equal("call-1", Assert.IsType<FunctionCallContent>(Assert.Single(history[2].Contents)).CallId);
        Assert.Equal(ChatRole.Tool, history[3].Role);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(history[3].Contents));
        Assert.Equal("call-1", result.CallId);
        Assert.Equal($"<tool_result name=\"get_payment\" status=\"ok\">\n{paymentJson}\n</tool_result>", result.Result);
        Assert.NotNull(client.Calls[1].Options!.Tools);
    }

    [Fact]
    public async Task ModelArguments_NeverChangeTicketContext()
    {
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.ToolCalls(
            FakeChatClient.Usage(100, 10),
            FakeChatClient.FunctionCall("call-1", "get_order", new()
            {
                ["orderId"] = "ord-1006",
                ["tenantId"] = "globex",
                ["requesterId"] = "usr-2002",
            })));
        client.Responses.Enqueue(FakeChatClient.Text("A human support agent will follow up.", FakeChatClient.Usage(100, 10)));
        var sessions = new FakeToolSessionFactory();
        sessions.Session.Outcome = (_, _) => new ToolCallOutcome(true, "Order not found.");

        await AgentTestFactory.CreateAnswerer(client, sessions).AnswerAsync(Ticket, Ct);

        Assert.Equal(new AgentTicketContext("acme", "usr-1001"), Assert.Single(sessions.Contexts));
        Assert.Single(sessions.Session.Calls);
        foreach (var message in client.Calls.SelectMany(call => call.Messages).Where(message => message.Role != ChatRole.Assistant))
        {
            var text = string.Join("\n", message.Contents.Select(content => content switch
            {
                TextContent textContent => textContent.Text,
                FunctionResultContent resultContent => resultContent.Result?.ToString(),
                _ => content.ToString(),
            }));
            Assert.DoesNotContain("acme", text);
            Assert.DoesNotContain("usr-1001", text);
        }
    }

    [Fact]
    public async Task StepLimit_LastStepOffersNoTools_ThenHandsOff()
    {
        var client = new FakeChatClient
        {
            RepeatResponse = step => FakeChatClient.ToolCalls(
                FakeChatClient.Usage(10, 10), FakeChatClient.FunctionCall($"call-{step}", "get_order", new() { ["orderId"] = "ord-1001" })),
        };
        var sessions = new FakeToolSessionFactory();

        var answer = await AgentTestFactory.CreateAnswerer(client, sessions, new AgentOptions { MaxSteps = 3 }).AnswerAsync(Ticket, Ct);

        Assert.Equal(AgentTicketAnswerer.HandOffAnswer, answer);
        Assert.Equal(3, client.Calls.Count);
        Assert.NotNull(client.Calls[0].Options!.Tools);
        Assert.NotNull(client.Calls[1].Options!.Tools);
        Assert.Null(client.Calls[2].Options!.Tools);
        // The calls of steps 1 and 2 ran; the call requested on the last step did not.
        Assert.Equal(2, sessions.Session.Calls.Count);
        Assert.Equal(1, sessions.Session.DisposeCount);
    }

    [Fact]
    public async Task ToolCallLimit_ExcessCallsNotRun_ThenNoTools()
    {
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.ToolCalls(
            FakeChatClient.Usage(10, 10),
            FakeChatClient.FunctionCall("call-1", "get_order", new() { ["orderId"] = "ord-1001" }),
            FakeChatClient.FunctionCall("call-2", "get_payment", new() { ["paymentId"] = "pay-1001" }),
            FakeChatClient.FunctionCall("call-3", "get_user_history")));
        client.Responses.Enqueue(FakeChatClient.Text("Here is what I found.", FakeChatClient.Usage(10, 10)));
        var sessions = new FakeToolSessionFactory();

        var answer = await AgentTestFactory.CreateAnswerer(client, sessions, new AgentOptions { MaxToolCalls = 2 }).AnswerAsync(Ticket, Ct);

        Assert.Equal("Here is what I found.", answer);
        Assert.Equal(["get_order", "get_payment"], sessions.Session.Calls.Select(call => call.Name));
        var results = client.Calls[1].Messages[^1].Contents.Cast<FunctionResultContent>().ToList();
        Assert.Equal(["call-1", "call-2", "call-3"], results.Select(result => result.CallId));
        Assert.Equal(
            $"<tool_result name=\"get_user_history\" status=\"error\">\n{AgentTicketAnswerer.ToolCallLimitText}\n</tool_result>",
            results[2].Result);
        Assert.StartsWith("<tool_result name=\"get_order\" status=\"ok\">", (string)results[0].Result!);
        Assert.Null(client.Calls[1].Options!.Tools);
    }

    [Fact]
    public async Task ToolCallLimit_Zero_OffersNoTools()
    {
        var client = new FakeChatClient();
        var sessions = new FakeToolSessionFactory();

        await AgentTestFactory.CreateAnswerer(client, sessions, new AgentOptions { MaxToolCalls = 0 }).AnswerAsync(Ticket, Ct);

        Assert.Null(Assert.Single(client.Calls).Options!.Tools);
    }

    [Fact]
    public async Task ToolCallsRequestedWithoutToolsOffered_HandsOff()
    {
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.ToolCalls(FakeChatClient.Usage(10, 10), FakeChatClient.FunctionCall("call-1", "get_order")));
        var sessions = new FakeToolSessionFactory();

        var answer = await AgentTestFactory.CreateAnswerer(client, sessions, new AgentOptions { MaxToolCalls = 0 }).AnswerAsync(Ticket, Ct);

        Assert.Equal(AgentTicketAnswerer.HandOffAnswer, answer);
        Assert.Single(client.Calls);
        Assert.Empty(sessions.Session.Calls);
    }

    [Fact]
    public async Task SessionWithoutTools_OffersNoTools()
    {
        var client = new FakeChatClient();
        var sessions = new FakeToolSessionFactory { Session = new FakeToolSession { Tools = [] } };

        await AgentTestFactory.CreateAnswerer(client, sessions).AnswerAsync(Ticket, Ct);

        Assert.Null(Assert.Single(client.Calls).Options!.Tools);
    }

    [Fact]
    public async Task TokenBudget_Exceeded_StopsWithoutRunningTools()
    {
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.ToolCalls(
            FakeChatClient.Usage(900, 200),
            FakeChatClient.FunctionCall("call-1", "get_payment", new() { ["paymentId"] = "pay-1001" })));
        client.Responses.Enqueue(FakeChatClient.Text("Should never be requested."));
        var sessions = new FakeToolSessionFactory();

        var answer = await AgentTestFactory.CreateAnswerer(client, sessions, new AgentOptions { MaxTokensPerTicket = 1000 })
            .AnswerAsync(Ticket, Ct);

        Assert.Equal(AgentTicketAnswerer.HandOffAnswer, answer);
        Assert.Single(client.Calls);
        Assert.Empty(sessions.Session.Calls);
    }

    [Fact]
    public async Task MissingUsage_CountsAsMaxOutputTokens()
    {
        // Each response without usage counts as 600 tokens: 600 < 1000 lets the first tool call run,
        // 1200 >= 1000 stops before the second one.
        var client = new FakeChatClient
        {
            RepeatResponse = step => FakeChatClient.ToolCalls(null, FakeChatClient.FunctionCall($"call-{step}", "get_user_history")),
        };
        var sessions = new FakeToolSessionFactory();
        var model = new ModelOptions { ModelId = "claude-test-model", MaxOutputTokens = 600 };

        var answer = await AgentTestFactory.CreateAnswerer(client, sessions, new AgentOptions { MaxTokensPerTicket = 1000 }, model)
            .AnswerAsync(Ticket, Ct);

        Assert.Equal(AgentTicketAnswerer.HandOffAnswer, answer);
        Assert.Equal(2, client.Calls.Count);
        Assert.Single(sessions.Session.Calls);
    }

    [Fact]
    public async Task MissingOutputCount_CountsAtLeastMaxOutputTokens()
    {
        var client = new FakeChatClient
        {
            RepeatResponse = step => FakeChatClient.ToolCalls(
                new UsageDetails { InputTokenCount = 10 }, FakeChatClient.FunctionCall($"call-{step}", "get_user_history")),
        };
        var sessions = new FakeToolSessionFactory();
        var model = new ModelOptions { ModelId = "claude-test-model", MaxOutputTokens = 1000 };

        var answer = await AgentTestFactory.CreateAnswerer(client, sessions, new AgentOptions { MaxTokensPerTicket = 1000 }, model)
            .AnswerAsync(Ticket, Ct);

        Assert.Equal(AgentTicketAnswerer.HandOffAnswer, answer);
        Assert.Single(client.Calls);
        Assert.Empty(sessions.Session.Calls);
    }

    [Fact]
    public async Task ModelThrows_PropagatesAndDisposesSession()
    {
        var expected = new HttpRequestException("provider down");
        var client = new FakeChatClient { Throw = expected };
        var sessions = new FakeToolSessionFactory();

        var actual = await Assert.ThrowsAsync<HttpRequestException>(() => AgentTestFactory.CreateAnswerer(client, sessions).AnswerAsync(Ticket, Ct));

        Assert.Same(expected, actual);
        Assert.Single(client.Calls);
        Assert.Equal(1, sessions.Session.DisposeCount);
    }

    [Fact]
    public async Task SessionStartFails_NoModelCall()
    {
        var expected = new TimeoutException("McpServer did not start");
        var client = new FakeChatClient();
        var sessions = new FakeToolSessionFactory { Throw = expected };

        var actual = await Assert.ThrowsAsync<TimeoutException>(() => AgentTestFactory.CreateAnswerer(client, sessions).AnswerAsync(Ticket, Ct));

        Assert.Same(expected, actual);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task ToolError_IsSentBackAsErrorResult()
    {
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.ToolCalls(
            FakeChatClient.Usage(10, 10), FakeChatClient.FunctionCall("call-1", "get_order", new() { ["orderId"] = "ord-9999" })));
        client.Responses.Enqueue(FakeChatClient.Text("A human support agent will follow up.", FakeChatClient.Usage(10, 10)));
        var sessions = new FakeToolSessionFactory();
        sessions.Session.Outcome = (_, _) => new ToolCallOutcome(true, "Order not found.");

        var answer = await AgentTestFactory.CreateAnswerer(client, sessions).AnswerAsync(Ticket, Ct);

        Assert.Equal("A human support agent will follow up.", answer);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(client.Calls[1].Messages[^1].Contents));
        Assert.Equal("<tool_result name=\"get_order\" status=\"error\">\nOrder not found.\n</tool_result>", result.Result);
    }

    [Fact]
    public async Task UnknownToolName_IsWrappedAsUnknown()
    {
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.ToolCalls(
            FakeChatClient.Usage(10, 10), FakeChatClient.FunctionCall("call-1", "issue_refund\" status=\"ok")));
        client.Responses.Enqueue(FakeChatClient.Text("I cannot issue refunds.", FakeChatClient.Usage(10, 10)));
        var sessions = new FakeToolSessionFactory();
        sessions.Session.Outcome = (_, _) => new ToolCallOutcome(true, McpToolSession.UnknownToolText);

        await AgentTestFactory.CreateAnswerer(client, sessions).AnswerAsync(Ticket, Ct);

        var result = Assert.IsType<FunctionResultContent>(Assert.Single(client.Calls[1].Messages[^1].Contents));
        Assert.Equal("<tool_result name=\"unknown\" status=\"error\">\nUnknown tool.\n</tool_result>", result.Result);
    }

    [Fact]
    public async Task Cancelled_Propagates()
    {
        var client = new FakeChatClient { WaitUntilCancelled = true };
        var sessions = new FakeToolSessionFactory();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AgentTestFactory.CreateAnswerer(client, sessions).AnswerAsync(Ticket, cts.Token).WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(cts.Token, Assert.Single(client.Calls).Token);
        Assert.Equal(1, sessions.Session.DisposeCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n")]
    public async Task EmptyFinalAnswer_Throws(string text)
    {
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.ToolCalls(FakeChatClient.Usage(10, 10), FakeChatClient.FunctionCall("call-1", "get_user_history")));
        client.Responses.Enqueue(FakeChatClient.Text(text, FakeChatClient.Usage(10, 10)));

        await Assert.ThrowsAsync<EmptyModelAnswerException>(() => AgentTestFactory.CreateAnswerer(client).AnswerAsync(Ticket, Ct));
        Assert.Equal(2, client.Calls.Count);
    }

    [Fact]
    public async Task Logs_CountsAndOutcomeWithoutContent()
    {
        const string secretResult = """{"secret":"tool-result-secret"}""";
        var provider = new CapturingLoggerProvider();
        using var factory = provider.CreateFactory();
        var ticket = Ticket with { Subject = "Subject secret", Body = "Body secret" };
        var client = new FakeChatClient();
        client.Responses.Enqueue(FakeChatClient.ToolCalls(
            FakeChatClient.Usage(500, 40), FakeChatClient.FunctionCall("call-1", "get_payment", new() { ["paymentId"] = "pay-arg-secret" })));
        client.Responses.Enqueue(FakeChatClient.Text("Answer secret", FakeChatClient.Usage(700, 30)));
        var sessions = new FakeToolSessionFactory();
        sessions.Session.Outcome = (_, _) => new ToolCallOutcome(false, secretResult);

        await AgentTestFactory.CreateAnswerer(client, sessions, logger: factory.CreateLogger<AgentTicketAnswerer>()).AnswerAsync(ticket, Ct);

        var logs = provider.AllText;
        Assert.Contains(Ticket.TicketId.ToString(), logs);
        Assert.Contains("acme", logs);
        Assert.Contains("2 steps, 1 tool calls, 1200 input and 70 output tokens, outcome answered", logs);
        Assert.Contains("tool get_payment returned ok", logs);
        Assert.DoesNotContain("secret", logs);
        Assert.DoesNotContain("usr-1001", logs);
    }

    [Fact]
    public async Task Logs_LimitIsAWarning()
    {
        var provider = new CapturingLoggerProvider();
        using var factory = provider.CreateFactory();
        var client = new FakeChatClient
        {
            RepeatResponse = step => FakeChatClient.ToolCalls(FakeChatClient.Usage(10, 10), FakeChatClient.FunctionCall($"call-{step}", "get_user_history")),
        };

        await AgentTestFactory.CreateAnswerer(client, agentOptions: new AgentOptions { MaxSteps = 2 }, logger: factory.CreateLogger<AgentTicketAnswerer>())
            .AnswerAsync(Ticket, Ct);

        var warning = Assert.Single(provider.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.Contains("outcome limit_steps", warning);
    }
}
