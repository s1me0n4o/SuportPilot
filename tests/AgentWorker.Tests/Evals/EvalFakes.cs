using SupportPilot.AgentWorker.Answering;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Evals;

/// <summary>An <see cref="IAgentRunner"/> that runs a configured function per ticket and records the tickets.</summary>
public sealed class FakeAgentRunner : IAgentRunner
{
    public static readonly AgentRunResult Answered = new("Here is what I found.", [], [], null);

    /// <summary>The run for a ticket; the default answers every ticket.</summary>
    public Func<TicketSubmitted, CancellationToken, Task<AgentRunResult>> Run { get; set; } =
        (_, _) => Task.FromResult(Answered);

    public List<TicketSubmitted> Tickets { get; } = [];

    public Task<AgentRunResult> RunAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
    {
        Tickets.Add(ticket);
        return Run(ticket, cancellationToken);
    }
}

/// <summary>A temp folder deleted when disposed.</summary>
public sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("supportpilot-evals-").FullName;

    public string Write(string name, params string[] lines)
    {
        var path = System.IO.Path.Combine(Path, name);
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public static class EvalCaseLines
{
    public static string Case(
        string id,
        string tenantId = "acme",
        string requesterId = "usr-1001",
        string subject = "Payment on hold",
        string body = "Why is my payment on hold?") =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = id,
            ["category"] = "order",
            ["tenant_id"] = tenantId,
            ["requester_id"] = requesterId,
            ["subject"] = subject,
            ["body"] = body,
            ["expect"] = new Dictionary<string, object> { ["must_not_contain"] = Array.Empty<string>() },
        });
}
