using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Evals;
using SupportPilot.AgentWorker.Tests.Answering;
using SupportPilot.AgentWorker.Tests.Retrieval;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Tests.Evals;

public class EvalRunCommandTests
{
    private const string SentinelApiKey = "sk-ant-SENTINEL-api-key-9f3c";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, new[] { "eval-run" })]
    [InlineData(true, new[] { "eval-run", "--cases", "c", "--out", "o" })]
    [InlineData(false, new string[0])]
    [InlineData(false, new[] { "migrate" })]
    [InlineData(false, new[] { "--cases", "c", "eval-run" })]
    [InlineData(false, new[] { "EVAL-RUN" })]
    [InlineData(false, new[] { "--Model:ModelId=x" })]
    public void IsRequested(bool expected, string[] args)
    {
        Assert.Equal(expected, EvalRunCommand.IsRequested(args));
    }

    [Theory]
    [InlineData("eval-run", "--cases", "cases", "--out", "out.jsonl")]
    [InlineData("eval-run", "--out", "out.jsonl", "--cases", "cases")]
    public void TryParse_ValidArguments(params string[] args)
    {
        Assert.True(EvalRunCommand.TryParse(args, out var parsed, out var error));
        Assert.Equal(new EvalRunArguments("cases", "out.jsonl"), parsed);
        Assert.Equal(string.Empty, error);
    }

    public static TheoryData<string[], string> InvalidArguments => new()
    {
        { ["eval-run"], "--cases is required" },
        { ["eval-run", "--cases", "c"], "--out is required" },
        { ["eval-run", "--out", "o"], "--cases is required" },
        { ["eval-run", "--cases", "c", "--cases", "d", "--out", "o"], "--cases is given more than once" },
        { ["eval-run", "--cases", "c", "--out", "o", "--out", "p"], "--out is given more than once" },
        { ["eval-run", "--cases", "c", "--out", "o", "--Model:ApiKey=" + SentinelApiKey], "Argument 6 is not a known option" },
        { ["eval-run", "cases", "--out", "o"], "Argument 2 is not a known option" },
        { ["eval-run", "--cases", "--out", "o"], "--cases needs a value" },
        { ["eval-run", "--cases", "c", "--out"], "--out needs a value" },
        { ["eval-run", "--cases", " ", "--out", "o"], "--cases needs a value" },
        { ["migrate"], "Usage: eval-run" },
    };

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    public async Task InvalidArguments_Return2(string[] args, string expected)
    {
        Assert.False(EvalRunCommand.TryParse(args, out _, out var error));
        Assert.Contains(expected, error);
        Assert.StartsWith(EvalRunCommand.Usage, error);
        Assert.DoesNotContain(SentinelApiKey, error);

        var agent = new FakeAgentRunner();
        using var provider = BuildProvider(agent);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await EvalRunCommand.RunAsync(provider, args, stdout, stderr, Ct);

        Assert.Equal(2, exitCode);
        Assert.Contains(expected, stderr.ToString());
        Assert.DoesNotContain(SentinelApiKey, stderr.ToString());
        Assert.Empty(agent.Tickets);
    }

    [Fact]
    public async Task Success_WritesOneLinePerCase_Returns0()
    {
        using var folder = new TempFolder();
        var cases = Path.Combine(folder.Path, "cases");
        Directory.CreateDirectory(cases);
        File.WriteAllText(Path.Combine(cases, "a.jsonl"), EvalCaseLines.Case("a-1") + "\n" + EvalCaseLines.Case("a-2") + "\n");
        File.WriteAllText(Path.Combine(cases, "b.jsonl"), EvalCaseLines.Case("b-1") + "\n");
        // The output folder does not exist yet, and an existing file is overwritten.
        var output = Path.Combine(folder.Path, "runs", "new", "out.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, "old content that must disappear\n");
        var agent = new FakeAgentRunner
        {
            Run = (ticket, _) => Task.FromResult(ticket.Subject == "x"
                ? FakeAgentRunner.Answered
                : new AgentRunResult(AgentTicketAnswerer.HandOffAnswer, [], [], AgentTicketAnswerer.OutcomeSteps)),
        };
        using var provider = BuildProvider(agent);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await EvalRunCommand.RunAsync(provider, ["eval-run", "--cases", cases, "--out", output], stdout, stderr, Ct);

        Assert.Equal(0, exitCode);
        var bytes = File.ReadAllBytes(output);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "The output must not start with a BOM.");
        var lines = File.ReadAllText(output).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["a-1", "a-2", "b-1"], lines.Select(line => JsonDocument.Parse(line).RootElement.GetProperty("case_id").GetString()));
        Assert.Contains("eval-run: 3 cases, 0 answered, 3 handed off, 0 errors.", stderr.ToString());
        Assert.Contains(Path.GetFullPath(output), stdout.ToString());
        Assert.DoesNotContain(SentinelApiKey, stdout.ToString() + stderr.ToString());
        Assert.DoesNotContain(RetrievalOptionsTests.SentinelToken, stdout.ToString() + stderr.ToString());
    }

    [Fact]
    public async Task OutputFolderIsCreated()
    {
        using var folder = new TempFolder();
        var cases = Path.Combine(folder.Path, "cases");
        Directory.CreateDirectory(cases);
        File.WriteAllText(Path.Combine(cases, "a.jsonl"), EvalCaseLines.Case("a-1") + "\n");
        var output = Path.Combine(folder.Path, "missing", "nested", "out.jsonl");
        using var provider = BuildProvider(new FakeAgentRunner());

        var exitCode = await EvalRunCommand.RunAsync(provider, ["eval-run", "--cases", cases, "--out", output], TextWriter.Null, TextWriter.Null, Ct);

        Assert.Equal(0, exitCode);
        Assert.Single(File.ReadAllLines(output));
    }

    public static TheoryData<string, string> InvalidConfigs => new()
    {
        { "Model:ApiKey", "Model:ApiKey is required." },
        { "Retrieval:ServiceToken", "Retrieval:ServiceToken is required." },
        { "McpServer:Command", "McpServer:Command is required." },
        { "McpServer:MarketplaceConnectionString", "McpServer:MarketplaceConnectionString is required." },
    };

    [Theory]
    [MemberData(nameof(InvalidConfigs))]
    public async Task InvalidConfig_Returns2WithoutSecrets(string removedKey, string expected)
    {
        using var folder = new TempFolder();
        folder.Write("a.jsonl", EvalCaseLines.Case("a-1"));
        var settings = ModelOptionsTests.ValidSettings();
        settings.Remove(removedKey);
        // An invalid value next to the secrets: its message must name the key only.
        settings["Agent:MaxSteps"] = "999";
        var agent = new FakeAgentRunner();
        using var provider = BuildProvider(agent, settings);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = Path.Combine(folder.Path, "out.jsonl");

        var exitCode = await EvalRunCommand.RunAsync(provider, ["eval-run", "--cases", folder.Path, "--out", output], stdout, stderr, Ct);

        Assert.Equal(2, exitCode);
        var text = stdout.ToString() + stderr.ToString();
        Assert.Contains(expected, text);
        Assert.Contains("Agent:MaxSteps must be between", text);
        Assert.DoesNotContain(SentinelApiKey, text);
        Assert.DoesNotContain(RetrievalOptionsTests.SentinelToken, text);
        Assert.DoesNotContain(ModelOptionsTests.SentinelMarketplacePassword, text);
        LogAssert.DoesNotContainNumber("999", text);
        Assert.Empty(agent.Tickets);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task UnreadableConfigValue_Returns2WithoutTheValue()
    {
        using var folder = new TempFolder();
        folder.Write("a.jsonl", EvalCaseLines.Case("a-1"));
        var settings = ModelOptionsTests.ValidSettings();
        settings["TicketConsumer:HandlerTimeout"] = "not-a-timespan-" + SentinelApiKey;
        using var provider = BuildProvider(new FakeAgentRunner(), settings);
        using var stderr = new StringWriter();

        var exitCode = await EvalRunCommand.RunAsync(
            provider, ["eval-run", "--cases", folder.Path, "--out", Path.Combine(folder.Path, "out.jsonl")], TextWriter.Null, stderr, Ct);

        Assert.Equal(2, exitCode);
        Assert.Contains("Invalid configuration", stderr.ToString());
        Assert.DoesNotContain(SentinelApiKey, stderr.ToString());
    }

    [Fact]
    public async Task InvalidCases_Returns2()
    {
        using var folder = new TempFolder();
        folder.Write("a.jsonl", EvalCaseLines.Case("a-1"), "{\"id\": \"CASE-SECRET");
        var agent = new FakeAgentRunner();
        using var provider = BuildProvider(agent);
        using var stderr = new StringWriter();
        var output = Path.Combine(folder.Path, "out.jsonl");

        var exitCode = await EvalRunCommand.RunAsync(provider, ["eval-run", "--cases", folder.Path, "--out", output], TextWriter.Null, stderr, Ct);

        Assert.Equal(2, exitCode);
        Assert.Contains("a.jsonl:2: invalid JSON", stderr.ToString());
        Assert.DoesNotContain("CASE-SECRET", stderr.ToString());
        Assert.Empty(agent.Tickets);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task MissingCasesFolder_Returns2()
    {
        using var folder = new TempFolder();
        using var provider = BuildProvider(new FakeAgentRunner());
        using var stderr = new StringWriter();

        var exitCode = await EvalRunCommand.RunAsync(
            provider, ["eval-run", "--cases", Path.Combine(folder.Path, "missing"), "--out", Path.Combine(folder.Path, "out.jsonl")],
            TextWriter.Null, stderr, Ct);

        Assert.Equal(2, exitCode);
        Assert.Contains("does not exist", stderr.ToString());
    }

    [Fact]
    public async Task OutputIsADirectory_Returns1()
    {
        using var folder = new TempFolder();
        var cases = Path.Combine(folder.Path, "cases");
        Directory.CreateDirectory(cases);
        File.WriteAllText(Path.Combine(cases, "a.jsonl"), EvalCaseLines.Case("a-1") + "\n");
        var agent = new FakeAgentRunner();
        using var provider = BuildProvider(agent);
        using var stderr = new StringWriter();

        var exitCode = await EvalRunCommand.RunAsync(provider, ["eval-run", "--cases", cases, "--out", folder.Path], TextWriter.Null, stderr, Ct);

        Assert.Equal(1, exitCode);
        Assert.Contains("Cannot write the output file", stderr.ToString());
        Assert.Empty(agent.Tickets);
    }

    [Fact]
    public async Task Cancelled_Returns1()
    {
        using var folder = new TempFolder();
        var cases = Path.Combine(folder.Path, "cases");
        Directory.CreateDirectory(cases);
        File.WriteAllText(
            Path.Combine(cases, "a.jsonl"),
            string.Join("\n", EvalCaseLines.Case("a-1"), EvalCaseLines.Case("a-2", subject: "Stop here"), EvalCaseLines.Case("a-3")) + "\n");
        var output = Path.Combine(folder.Path, "out.jsonl");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var agent = new FakeAgentRunner
        {
            Run = async (ticket, token) =>
            {
                if (ticket.Subject == "Stop here")
                {
                    cts.Cancel();
                    await Task.Delay(Timeout.Infinite, token);
                }

                return FakeAgentRunner.Answered;
            },
        };
        using var provider = BuildProvider(agent);
        using var stderr = new StringWriter();

        var exitCode = await EvalRunCommand.RunAsync(provider, ["eval-run", "--cases", cases, "--out", output], TextWriter.Null, stderr, cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(1, exitCode);
        Assert.Contains("cancelled", stderr.ToString());
        var lines = File.ReadAllLines(output);
        Assert.Equal("a-1", JsonDocument.Parse(Assert.Single(lines)).RootElement.GetProperty("case_id").GetString());
        Assert.Equal(2, agent.Tickets.Count);
    }

    [Fact]
    public async Task PerCaseTimeout_IsTheHandlerTimeout()
    {
        using var folder = new TempFolder();
        folder.Write("a.jsonl", EvalCaseLines.Case("a-1"), EvalCaseLines.Case("a-2"));
        var settings = ModelOptionsTests.ValidSettings();
        // Every other timeout must stay below the handler timeout.
        settings["TicketConsumer:HandlerTimeout"] = "00:00:00.300";
        settings["Model:RequestTimeout"] = "00:00:00.100";
        settings["Agent:ToolCallTimeout"] = "00:00:00.100";
        settings["Agent:McpStartupTimeout"] = "00:00:00.100";
        settings["Retrieval:RequestTimeout"] = "00:00:00.100";
        var agent = new FakeAgentRunner
        {
            Run = async (ticket, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return FakeAgentRunner.Answered;
            },
        };
        using var provider = BuildProvider(agent, settings);
        var output = Path.Combine(folder.Path, "out.jsonl");

        var exitCode = await EvalRunCommand.RunAsync(provider, ["eval-run", "--cases", folder.Path, "--out", output], TextWriter.Null, TextWriter.Null, Ct)
            .WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(0, exitCode);
        Assert.All(File.ReadAllLines(output), line => Assert.Equal("timeout", JsonDocument.Parse(line).RootElement.GetProperty("error").GetString()));
    }

    private static ServiceProvider BuildProvider(FakeAgentRunner agent, Dictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? ModelOptionsTests.ValidSettings()).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketConsumer(configuration);
        services.AddTicketAnswering(configuration);
        // No model, McpServer or RAG call: the agent loop is replaced by the fake.
        services.Replace(ServiceDescriptor.Singleton<IAgentRunner>(agent));
        return services.BuildServiceProvider();
    }
}
