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
/// An in-memory answer store with a configurable stored ticket and save result. Records the calls.
/// </summary>
public sealed class FakeTicketAnswerStore : ITicketAnswerStore
{
    public sealed record SavedAnswer(Guid TicketId, string TenantId, string Answer, DateTimeOffset AnsweredAt);

    /// <summary>The stored ticket's status; null means the tenant has no ticket with this id.</summary>
    public TicketStatus? Status { get; set; } = TicketStatus.Pending;

    public string StoredSubject { get; set; } = "Stored subject secret";

    public string StoredBody { get; set; } = "Stored body secret ✓";

    public bool SaveResult { get; set; } = true;

    public Exception? SaveThrows { get; set; }

    public List<(Guid TicketId, string TenantId)> GetCalls { get; } = [];

    public List<SavedAnswer> Saves { get; } = [];

    public Task<StoredTicket?> GetAsync(Guid ticketId, string tenantId, CancellationToken cancellationToken)
    {
        GetCalls.Add((ticketId, tenantId));
        return Task.FromResult(Status is { } status ? new StoredTicket(status, StoredSubject, StoredBody) : null);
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

/// <summary>
/// An <see cref="HttpMessageHandler"/> for the model SDK that never touches the network: it answers every
/// request with a fixed status code or waits until the request is cancelled. Counts the requests.
/// </summary>
public sealed class FakeModelHttpHandler : HttpMessageHandler
{
    private int _requests;

    public System.Net.HttpStatusCode StatusCode { get; set; } = System.Net.HttpStatusCode.InternalServerError;

    public bool WaitUntilCancelled { get; set; }

    public int Requests => Volatile.Read(ref _requests);

    public HttpClient CreateClient() => new(this) { Timeout = Timeout.InfiniteTimeSpan };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requests);
        if (WaitUntilCancelled)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return new HttpResponseMessage(StatusCode)
        {
            RequestMessage = request,
            Content = new StringContent(
                """{"type":"error","error":{"type":"api_error","message":"fake failure"}}""",
                System.Text.Encoding.UTF8,
                "application/json"),
        };
    }
}
