using Microsoft.Extensions.AI;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Answering;

/// <summary>
/// An <see cref="IChatClient"/> that returns fixed text, throws, or waits until cancelled.
/// Records every call's messages, options and token. Never touches the network.
/// </summary>
public sealed class FakeChatClient : IChatClient
{
    public sealed record Call(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options, CancellationToken Token);

    public string ResponseText { get; set; } = "Thanks for reaching out. A human agent will follow up.";

    public Exception? Throw { get; set; }

    public bool WaitUntilCancelled { get; set; }

    public List<Call> Calls { get; } = [];

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Calls.Add(new Call(messages.ToList(), options, cancellationToken));
        if (WaitUntilCancelled)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, ResponseText));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>
/// Returns a fixed answer, throws, or waits until cancelled. Records the tickets it was asked about.
/// </summary>
public sealed class FakeTicketAnswerer : ITicketAnswerer
{
    public string Answer { get; set; } = "Your order ships tomorrow.";

    public Exception? Throw { get; set; }

    public bool WaitUntilCancelled { get; set; }

    public List<TicketSubmitted> Tickets { get; } = [];

    public async Task<string> AnswerAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
    {
        Tickets.Add(ticket);
        if (WaitUntilCancelled)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        return Answer;
    }
}

/// <summary>
/// An in-memory answer store with a configurable status and save result. Records the calls.
/// </summary>
public sealed class FakeTicketAnswerStore : ITicketAnswerStore
{
    public sealed record SavedAnswer(Guid TicketId, string TenantId, string Answer, DateTimeOffset AnsweredAt);

    public TicketStatus? Status { get; set; } = TicketStatus.Pending;

    public bool SaveResult { get; set; } = true;

    public Exception? SaveThrows { get; set; }

    public List<(Guid TicketId, string TenantId)> StatusCalls { get; } = [];

    public List<SavedAnswer> Saves { get; } = [];

    public Task<TicketStatus?> GetStatusAsync(Guid ticketId, string tenantId, CancellationToken cancellationToken)
    {
        StatusCalls.Add((ticketId, tenantId));
        return Task.FromResult(Status);
    }

    public Task<bool> SaveAnswerAsync(
        Guid ticketId, string tenantId, string answer, DateTimeOffset answeredAt, CancellationToken cancellationToken)
    {
        Saves.Add(new SavedAnswer(ticketId, tenantId, answer, answeredAt));
        if (SaveThrows is not null)
        {
            throw SaveThrows;
        }

        return Task.FromResult(SaveResult);
    }
}

public sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
