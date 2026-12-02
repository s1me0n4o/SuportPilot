using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Retrieval;
using SupportPilot.AgentWorker.Tests.Tickets;

namespace SupportPilot.AgentWorker.Tests.Retrieval;

public class RagPolicySearchClientTests
{
    private const string Token = "rag-SECRET-service-token-0123456789abcdef";
    private const string Query = "query-secret foreign currency fee";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RetrievalOptions Options(TimeSpan? timeout = null, int topK = 5) => new()
    {
        BaseUrl = "http://127.0.0.1:8010/rag/",
        ServiceToken = Token,
        TopK = topK,
        RequestTimeout = timeout ?? TimeSpan.FromSeconds(5),
    };

    private static RagPolicySearchClient Client(FakeRagHandler handler, RetrievalOptions? options = null, ILogger<RagPolicySearchClient>? logger = null) =>
        new(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            Microsoft.Extensions.Options.Options.Create(options ?? Options()),
            logger ?? NullLogger<RagPolicySearchClient>.Instance);

    private static string Result(int rank, string sourcePath = "acme/fees.md", string similarity = "0.83", string content = "result-secret: a fee of 2.5% applies.") => $$$"""
        {"rank":{{{rank}}},"score":0.0325,"similarity":{{{similarity}}},"trust":"untrusted","content":{{{JsonSerializer.Serialize(content)}}},
         "citation":{"document_id":"fees","title":"Acme Marketplace Fees","section":"Foreign-currency fee","source_path":"{{{sourcePath}}}","chunk_index":{{{rank}}}}}
        """;

    private static string Response(string tenant = "acme", params string[] results) =>
        $$"""{"tenant_id":"{{tenant}}","results":[{{string.Join(",", results)}}]}""";

    [Fact]
    public async Task Search_SendsTokenTenantQueryTopK_ParsesResults()
    {
        var handler = new FakeRagHandler
        {
            Body = Response("acme",
                Result(1),
                // No score field: the client never reads it.
                """{"rank":2,"similarity":null,"content":"BM25 only.","citation":{"document_id":"payouts","title":"Payouts","section":"Holds","source_path":"acme/payouts.md","chunk_index":0}}"""),
        };

        var result = await Client(handler, Options(topK: 7)).SearchAsync("acme", Query, Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri("http://127.0.0.1:8010/rag/search"), request.Uri);
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal(Token, request.AuthorizationParameter);
        Assert.Equal("application/json", request.ContentType);
        using (var body = JsonDocument.Parse(request.Body))
        {
            Assert.Equal(["tenant_id", "query", "top_k"], body.RootElement.EnumerateObject().Select(property => property.Name));
            Assert.Equal("acme", body.RootElement.GetProperty("tenant_id").GetString());
            Assert.Equal(Query, body.RootElement.GetProperty("query").GetString());
            Assert.Equal(7, body.RootElement.GetProperty("top_k").GetInt32());
        }

        Assert.True(result.Succeeded);
        Assert.Equal(
            [
                new PolicyChunk("result-secret: a fee of 2.5% applies.", 0.83, "fees", "Acme Marketplace Fees", "Foreign-currency fee", "acme/fees.md", 1),
                new PolicyChunk("BM25 only.", null, "payouts", "Payouts", "Holds", "acme/payouts.md", 0),
            ],
            result.Chunks);
    }

    [Fact]
    public async Task Search_KeepsAtMostTopKResults()
    {
        var handler = new FakeRagHandler { Body = Response("acme", Result(1), Result(2), Result(3)) };

        var result = await Client(handler, Options(topK: 2)).SearchAsync("acme", Query, Ct);

        Assert.True(result.Succeeded);
        Assert.Equal([1, 2], result.Chunks.Select(chunk => chunk.ChunkIndex));
    }

    [Fact]
    public async Task Search_NoResults_IsAnEmptySuccess()
    {
        var handler = new FakeRagHandler { Body = Response("acme") };

        var result = await Client(handler).SearchAsync("acme", Query, Ct);

        Assert.True(result.Succeeded);
        Assert.Empty(result.Chunks);
    }

    public static TheoryData<string> Failures => new()
    {
        "status-401", "status-503", "status-500", "status-404", "timeout", "transport", "transport-io",
        "malformed-json", "html", "empty-body", "not-an-object", "missing-tenant", "missing-results", "results-not-array",
        "result-not-object", "missing-content", "missing-similarity", "similarity-string", "missing-citation",
        "missing-source-path", "chunk-index-string", "chunk-index-fraction", "tenant-mismatch", "foreign-source-path",
        "prefix-source-path", "case-source-path",
    };

    /// <summary>
    /// Only the "timeout" case needs a short request timeout. Every other failure case answers at once, so it gets a
    /// long one: a 200 ms budget for them made the tests flaky under load (the timeout fired before the fake handler
    /// saw the request, so the case tested a timeout instead of its own failure).
    /// </summary>
    private static RetrievalOptions FailureOptions(string kind) =>
        Options(kind == "timeout" ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(30));

    private static void Configure(FakeRagHandler handler, string kind)
    {
        switch (kind)
        {
            case var status when status.StartsWith("status-", StringComparison.Ordinal):
                handler.StatusCode = (HttpStatusCode)int.Parse(status["status-".Length..], System.Globalization.CultureInfo.InvariantCulture);
                handler.Body = """{"error":"unauthorized"}""";
                break;
            case "timeout":
                handler.WaitUntilCancelled = true;
                break;
            case "transport":
                handler.Throw = new HttpRequestException($"connection refused {Token} {Query}");
                break;
            case "transport-io":
                handler.Throw = new IOException($"reset {Token}");
                break;
            case "malformed-json":
                handler.Body = """{"tenant_id":"acme","results":[""";
                break;
            case "html":
                handler.Body = "<html>Bad gateway</html>";
                break;
            case "empty-body":
                handler.Body = string.Empty;
                break;
            case "not-an-object":
                handler.Body = "[]";
                break;
            case "missing-tenant":
                handler.Body = $$"""{"results":[{{Result(1)}}]}""";
                break;
            case "missing-results":
                handler.Body = """{"tenant_id":"acme"}""";
                break;
            case "results-not-array":
                handler.Body = """{"tenant_id":"acme","results":{}}""";
                break;
            case "result-not-object":
                handler.Body = Response("acme", Result(1), "\"text\"");
                break;
            case "missing-content":
                handler.Body = Response("acme", Result(1).Replace("\"content\":", "\"text\":", StringComparison.Ordinal));
                break;
            case "missing-similarity":
                handler.Body = Response("acme", Result(1).Replace("\"similarity\":", "\"cosine\":", StringComparison.Ordinal));
                break;
            case "similarity-string":
                handler.Body = Response("acme", Result(1, similarity: "\"0.9\""));
                break;
            case "missing-citation":
                handler.Body = Response("acme", """{"rank":1,"similarity":0.9,"content":"x"}""");
                break;
            case "missing-source-path":
                handler.Body = Response("acme", Result(1).Replace("\"source_path\":", "\"path\":", StringComparison.Ordinal));
                break;
            case "chunk-index-string":
                handler.Body = Response("acme", Result(1).Replace("\"chunk_index\":1", "\"chunk_index\":\"1\"", StringComparison.Ordinal));
                break;
            case "chunk-index-fraction":
                handler.Body = Response("acme", Result(1).Replace("\"chunk_index\":1", "\"chunk_index\":1.5", StringComparison.Ordinal));
                break;
            case "tenant-mismatch":
                handler.Body = Response("globex", Result(1));
                break;
            case "foreign-source-path":
                handler.Body = Response("acme", Result(1), Result(2, sourcePath: "globex/fees.md"));
                break;
            case "prefix-source-path":
                handler.Body = Response("acme", Result(1, sourcePath: "acme-evil/fees.md"));
                break;
            case "case-source-path":
                handler.Body = Response("acme", Result(1, sourcePath: "ACME/fees.md"));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Search_Failure_ReturnsFailure(string kind)
    {
        var handler = new FakeRagHandler();
        Configure(handler, kind);

        var result = await Client(handler, FailureOptions(kind)).SearchAsync("acme", Query, Ct)
            .WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.False(result.Succeeded);
        Assert.Empty(result.Chunks);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Search_CallerCancelled_Throws()
    {
        var handler = new FakeRagHandler { WaitUntilCancelled = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Client(handler, Options(TimeSpan.FromSeconds(30))).SearchAsync("acme", Query, cts.Token).WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task Search_CallerAlreadyCancelled_Throws()
    {
        var handler = new FakeRagHandler { Body = Response("acme", Result(1)) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Client(handler).SearchAsync("acme", Query, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Search_DoesNotLogQueryOrToken()
    {
        var provider = new CapturingLoggerProvider();
        using var factory = provider.CreateFactory();
        var logger = factory.CreateLogger<RagPolicySearchClient>();

        foreach (var kind in new[] { "status-503", "transport", "malformed-json", "foreign-source-path", "timeout" })
        {
            var handler = new FakeRagHandler();
            Configure(handler, kind);
            await Client(handler, FailureOptions(kind), logger).SearchAsync("acme", Query, Ct);
        }

        var ok = new FakeRagHandler { Body = Response("acme", Result(1)) };
        await Client(ok, logger: logger).SearchAsync("acme", Query, Ct);

        var logs = provider.AllText;
        Assert.Contains("RAG search failed with status 503", logs);
        Assert.Contains("RAG search failed with HttpRequestException", logs);
        Assert.Contains("RAG search returned a malformed response", logs);
        Assert.Contains("RAG search returned a response or a result for another tenant", logs);
        Assert.Contains("RAG search did not respond in time", logs);
        Assert.DoesNotContain("secret", logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Token, logs);
        Assert.DoesNotContain("globex", logs);
    }

    /// <summary>
    /// Records each request (method, URI, authorization, content type, body) and answers with a fixed status and body;
    /// or throws, or waits until the request is cancelled. Never touches the network.
    /// </summary>
    private sealed class FakeRagHandler : HttpMessageHandler
    {
        public sealed record Request(HttpMethod Method, Uri? Uri, string? AuthorizationScheme, string? AuthorizationParameter, string? ContentType, string Body);

        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

        public string Body { get; set; } = """{"tenant_id":"acme","results":[]}""";

        public Exception? Throw { get; set; }

        public bool WaitUntilCancelled { get; set; }

        public List<Request> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Read the body without the request's token: the request is recorded even when a short timeout
            // fires while it is being read.
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(CancellationToken.None);
            Requests.Add(new Request(
                request.Method,
                request.RequestUri,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                request.Content?.Headers.ContentType?.MediaType,
                body));
            if (WaitUntilCancelled)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (Throw is not null)
            {
                throw Throw;
            }

            return new HttpResponseMessage(StatusCode)
            {
                RequestMessage = request,
                Content = new StringContent(Body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
