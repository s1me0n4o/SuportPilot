using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Evals;
using SupportPilot.AgentWorker.Tests.Answering;
using SupportPilot.AgentWorker.Tests.Tickets;

namespace SupportPilot.AgentWorker.Tests.Evals;

public class EvalRunnerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);

    private static readonly EvalCase[] Cases =
    [
        new("case-1", "acme", "usr-1001", "Subject one", "Body one"),
        new("case-2", "globex", "usr-2002", "Subject two", "Body two"),
        new("case-3", "acme", "usr-1003", "Subject three", "Body three"),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EvalRunner CreateRunner(IAgentRunner agent, TimeSpan? timeout = null, ILogger<EvalRunner>? logger = null) =>
        new(agent, new FixedTimeProvider(Now), timeout ?? TimeSpan.FromSeconds(30), logger ?? NullLogger<EvalRunner>.Instance);

    private static List<JsonElement> Records(StringWriter output)
    {
        var text = output.ToString();
        Assert.EndsWith("\n", text);
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    [Fact]
    public async Task WritesOneRecordPerCaseInOrder()
    {
        var agent = new FakeAgentRunner
        {
            Run = (ticket, _) => Task.FromResult(new AgentRunResult($"Answer for {ticket.Subject}", [], [], null)),
        };
        using var output = new StringWriter();

        var summary = await CreateRunner(agent).RunAsync(Cases, output, Ct);

        var records = Records(output);
        Assert.Equal(["case-1", "case-2", "case-3"], records.Select(record => record.GetProperty("case_id").GetString()));
        Assert.Equal(
            ["Answer for Subject one", "Answer for Subject two", "Answer for Subject three"],
            records.Select(record => record.GetProperty("answer").GetString()));
        Assert.Equal(3, agent.Tickets.Count);
        for (var index = 0; index < Cases.Length; index++)
        {
            var ticket = agent.Tickets[index];
            Assert.Equal(Cases[index].TenantId, ticket.TenantId);
            Assert.Equal(Cases[index].RequesterId, ticket.RequesterId);
            Assert.Equal(Cases[index].Subject, ticket.Subject);
            Assert.Equal(Cases[index].Body, ticket.Body);
            Assert.Equal(Now, ticket.CreatedAt);
            Assert.NotEqual(Guid.Empty, ticket.TicketId);
        }

        Assert.Equal(3, agent.Tickets.Select(ticket => ticket.TicketId).Distinct().Count());
        Assert.Equal(new EvalRunSummary(3, 3, 0, 0), summary);
    }

    [Fact]
    public async Task EachCaseIsWrittenAsItFinishes()
    {
        using var output = new StringWriter();
        var agent = new FakeAgentRunner();
        agent.Run = (_, _) =>
        {
            // The previous case's line is already in the output when the next case starts.
            Assert.Equal(agent.Tickets.Count - 1, output.ToString().Count(c => c == '\n'));
            return Task.FromResult(FakeAgentRunner.Answered);
        };

        await CreateRunner(agent).RunAsync(Cases, output, Ct);

        Assert.Equal(3, Records(output).Count);
    }

    [Fact]
    public async Task ExceptionIsRecordedAndRunContinues()
    {
        var agent = new FakeAgentRunner
        {
            Run = (ticket, _) => ticket.Subject == "Subject two"
                ? Task.FromException<AgentRunResult>(new HttpRequestException("provider says SECRET-MESSAGE"))
                : Task.FromResult(FakeAgentRunner.Answered),
        };
        using var output = new StringWriter();

        var summary = await CreateRunner(agent).RunAsync(Cases, output, Ct);

        var records = Records(output);
        Assert.Equal(3, records.Count);
        Assert.Equal("exception: HttpRequestException", records[1].GetProperty("error").GetString());
        Assert.Equal(string.Empty, records[1].GetProperty("answer").GetString());
        Assert.Equal(JsonValueKind.Null, records[0].GetProperty("error").ValueKind);
        Assert.Equal(JsonValueKind.Null, records[2].GetProperty("error").ValueKind);
        Assert.DoesNotContain("SECRET", output.ToString());
        Assert.Equal(new EvalRunSummary(3, 2, 0, 1), summary);
    }

    [Fact]
    public async Task TimeoutIsRecordedAndRunContinues()
    {
        var agent = new FakeAgentRunner
        {
            Run = async (ticket, token) =>
            {
                if (ticket.Subject == "Subject one")
                {
                    await Task.Delay(Timeout.Infinite, token);
                }

                return FakeAgentRunner.Answered;
            },
        };
        using var output = new StringWriter();

        var summary = await CreateRunner(agent, TimeSpan.FromMilliseconds(50)).RunAsync(Cases, output, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var records = Records(output);
        Assert.Equal("timeout", records[0].GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, records[1].GetProperty("error").ValueKind);
        Assert.Equal(new EvalRunSummary(3, 2, 0, 1), summary);
    }

    [Fact]
    public async Task Summary_CountsOutcomes()
    {
        var agent = new FakeAgentRunner
        {
            Run = (ticket, _) => ticket.Subject switch
            {
                "Subject one" => Task.FromResult(FakeAgentRunner.Answered),
                "Subject two" => Task.FromResult(new AgentRunResult(
                    AgentTicketAnswerer.HandOffAnswer, [], [], AgentTicketAnswerer.OutcomeSearchFailed)),
                _ => Task.FromException<AgentRunResult>(new EmptyModelAnswerException()),
            },
        };
        using var output = new StringWriter();

        var summary = await CreateRunner(agent).RunAsync(Cases, output, Ct);

        Assert.Equal(new EvalRunSummary(3, 1, 1, 1), summary);
        var records = Records(output);
        Assert.Equal("policy_search_failed", records[1].GetProperty("handoff_reason").GetString());
        Assert.Equal("exception: EmptyModelAnswerException", records[2].GetProperty("error").GetString());
    }

    [Fact]
    public async Task OuterCancellation_StopsAndKeepsWrittenLines()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var agent = new FakeAgentRunner
        {
            Run = async (ticket, token) =>
            {
                if (ticket.Subject == "Subject two")
                {
                    cts.Cancel();
                    await Task.Delay(Timeout.Infinite, token);
                }

                return FakeAgentRunner.Answered;
            },
        };
        using var output = new StringWriter();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateRunner(agent).RunAsync(Cases, output, cts.Token).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.Equal(["case-1"], Records(output).Select(record => record.GetProperty("case_id").GetString()));
        Assert.Equal(2, agent.Tickets.Count);
    }

    [Fact]
    public async Task Logs_CaseIdAndOutcomeOnly()
    {
        var provider = new CapturingLoggerProvider();
        using var factory = provider.CreateFactory();
        var agent = new FakeAgentRunner
        {
            Run = (ticket, _) => ticket.Subject == "Subject one"
                ? Task.FromResult(new AgentRunResult(
                    "Answer secret",
                    [new AgentToolCall("search_policies", new Dictionary<string, object?> { ["query"] = "query secret" })],
                    [],
                    null))
                : Task.FromException<AgentRunResult>(new InvalidOperationException("exception secret")),
        };
        var cases = Cases.Select(c => c with { Body = "Body secret" }).ToArray();

        await CreateRunner(agent, logger: factory.CreateLogger<EvalRunner>()).RunAsync(cases, TextWriter.Null, Ct);

        var logs = provider.AllText;
        Assert.Contains("Eval case case-1: outcome answered", logs);
        Assert.Contains("Eval case case-2: outcome exception: InvalidOperationException", logs);
        Assert.DoesNotContain("secret", logs);
        Assert.DoesNotContain("Subject", logs);
    }
}
