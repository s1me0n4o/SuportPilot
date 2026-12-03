using Microsoft.Extensions.AI;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Guardrails;
using SupportPilot.AgentWorker.Refunds;
using SupportPilot.AgentWorker.Retrieval;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Answering;

/// <summary>
/// An <see cref="IChatClient"/> that returns queued responses (text, function calls, usage), then a repeated
/// response or fixed text; or throws, or waits until cancelled. Records a snapshot of every call's messages,
/// its options and token. Never touches the network.
/// </summary>
public sealed class FakeChatClient : IChatClient
{
    public sealed record Call(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options, CancellationToken Token);

    public string ResponseText { get; set; } = "Thanks for reaching out. A human agent will follow up.";

    /// <summary>Returned in order, one per call, before <see cref="RepeatResponse"/> or <see cref="ResponseText"/>.</summary>
    public Queue<ChatResponse> Responses { get; } = new();

    /// <summary>Builds the response once the queue is empty; the argument is the 1-based call number.</summary>
    public Func<int, ChatResponse>? RepeatResponse { get; set; }

    public Exception? Throw { get; set; }

    public bool WaitUntilCancelled { get; set; }

    public List<Call> Calls { get; } = [];

    public static ChatResponse Text(string text, UsageDetails? usage = null) =>
        new(new ChatMessage(ChatRole.Assistant, text)) { Usage = usage };

    public static ChatResponse ToolCalls(UsageDetails? usage, params FunctionCallContent[] calls) =>
        new(new ChatMessage(ChatRole.Assistant, [.. calls])) { Usage = usage };

    public static FunctionCallContent FunctionCall(string callId, string name, Dictionary<string, object?>? arguments = null) =>
        new(callId, name, arguments ?? []);

    public static UsageDetails Usage(long input, long output) => new() { InputTokenCount = input, OutputTokenCount = output };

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

        if (Responses.TryDequeue(out var queued))
        {
            return queued;
        }

        return RepeatResponse is not null ? RepeatResponse(Calls.Count) : Text(ResponseText);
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
/// Returns a fixed answer and refund proposal, throws, or waits until cancelled. Records the tickets it was asked about.
/// </summary>
public sealed class FakeTicketAnswerer : ITicketAnswerer
{
    public string Answer { get; set; } = "Your order ships tomorrow.";

    public RefundProposal? RefundProposal { get; set; }

    public Exception? Throw { get; set; }

    public bool WaitUntilCancelled { get; set; }

    public List<TicketSubmitted> Tickets { get; } = [];

    public async Task<TicketAnswer> AnswerAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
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

        return new TicketAnswer(Answer, RefundProposal);
    }
}

/// <summary>
/// An in-memory answer store with a configurable stored ticket and save result. Records the calls.
/// </summary>
public sealed class FakeTicketAnswerStore : ITicketAnswerStore
{
    public sealed record SavedAnswer(Guid TicketId, string TenantId, string Answer, RefundProposal? Refund, DateTimeOffset AnsweredAt);

    /// <summary>The stored ticket's status; null means the tenant has no ticket with this id.</summary>
    public TicketStatus? Status { get; set; } = TicketStatus.Pending;

    public string StoredTenantId { get; set; } = "acme";

    public string StoredRequesterId { get; set; } = "usr-stored-1";

    public string StoredSubject { get; set; } = "Stored subject secret";

    public string StoredBody { get; set; } = "Stored body secret ✓";

    public AnswerSaveResult SaveResult { get; set; } = AnswerSaveResult.Saved;

    public Exception? SaveThrows { get; set; }

    public List<(Guid TicketId, string TenantId)> GetCalls { get; } = [];

    public List<SavedAnswer> Saves { get; } = [];

    public Task<StoredTicket?> GetAsync(Guid ticketId, string tenantId, CancellationToken cancellationToken)
    {
        GetCalls.Add((ticketId, tenantId));
        return Task.FromResult(Status is { } status ? new StoredTicket(StoredTenantId, StoredRequesterId, status, StoredSubject, StoredBody) : null);
    }

    public Task<AnswerSaveResult> SaveAnswerAsync(
        Guid ticketId,
        string tenantId,
        string answer,
        RefundProposal? refund,
        DateTimeOffset answeredAt,
        CancellationToken cancellationToken)
    {
        Saves.Add(new SavedAnswer(ticketId, tenantId, answer, refund, answeredAt));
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

/// <summary>
/// An <see cref="IPolicySearchClient"/> that returns queued results, then <see cref="Result"/>; or waits until
/// cancelled. Records the tenant and query of every search. Never touches the network.
/// </summary>
public sealed class FakePolicySearchClient : IPolicySearchClient
{
    public sealed record Search(string TenantId, string Query, CancellationToken Token);

    /// <summary>Returned in order, one per search, before <see cref="Result"/>.</summary>
    public Queue<PolicySearchResult> Results { get; } = new();

    public PolicySearchResult Result { get; set; } = PolicySearchResult.Success([]);

    public bool WaitUntilCancelled { get; set; }

    public List<Search> Searches { get; } = [];

    public static PolicyChunk Chunk(
        string documentId,
        int chunkIndex,
        double? similarity,
        string content = "Policy text.",
        string title = "Acme Marketplace Fees",
        string section = "Foreign-currency fee",
        string tenantId = "acme") =>
        new(content, similarity, documentId, title, section, $"{tenantId}/{documentId}.md", chunkIndex);

    public static PolicySearchResult Found(params PolicyChunk[] chunks) => PolicySearchResult.Success(chunks);

    public async Task<PolicySearchResult> SearchAsync(string tenantId, string query, CancellationToken cancellationToken)
    {
        Searches.Add(new Search(tenantId, query, cancellationToken));
        if (WaitUntilCancelled)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return Results.TryDequeue(out var queued) ? queued : Result;
    }
}

/// <summary>
/// An <see cref="IPromptInjectionScreen"/> that returns <see cref="Verdict"/> (or the result of <see cref="OnScreen"/>)
/// or throws <see cref="Throw"/>, and records every text it was given.
/// </summary>
public sealed class FakePromptInjectionScreen : IPromptInjectionScreen
{
    public ScreenVerdict Verdict { get; set; } = ScreenVerdict.Clean;

    public Func<string, ScreenVerdict>? OnScreen { get; set; }

    public Exception? Throw { get; set; }

    public List<string> Texts { get; } = [];

    public ScreenVerdict Screen(string text)
    {
        Texts.Add(text);
        if (Throw is not null)
        {
            throw Throw;
        }

        return OnScreen?.Invoke(text) ?? Verdict;
    }
}
