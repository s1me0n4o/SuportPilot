using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace SupportPilot.AgentWorker.Retrieval;

/// <summary>
/// Calls the RAG service's <c>POST /search</c> with the service bearer token. Every failure becomes
/// <see cref="PolicySearchResult.Failed"/>; only cancellation of the caller's token throws. A response for another
/// tenant, or any result whose source path is outside the requested tenant's folder, fails the whole search. Logs hold
/// the status code or exception type only, never the query, the token or result text.
/// </summary>
public sealed partial class RagPolicySearchClient : IPolicySearchClient
{
    private readonly HttpClient _httpClient;
    private readonly RetrievalOptions _options;
    private readonly ILogger<RagPolicySearchClient> _logger;

    public RagPolicySearchClient(HttpClient httpClient, IOptions<RetrievalOptions> options, ILogger<RagPolicySearchClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PolicySearchResult> SearchAsync(string tenantId, string query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(query);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, RetrievalOptions.SearchUri(_options.BaseUrl!))
            {
                Content = JsonContent.Create(new SearchRequest(tenantId, query, _options.TopK)),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ServiceToken);

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                LogFailedStatus(_logger, (int)response.StatusCode);
                return PolicySearchResult.Failed;
            }

            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            return Parse(body, tenantId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            LogTimedOut(_logger);
            return PolicySearchResult.Failed;
        }
        catch (Exception exception)
        {
            LogFailed(_logger, exception.GetType().Name);
            return PolicySearchResult.Failed;
        }
    }

    private PolicySearchResult Parse(byte[] body, string tenantId)
    {
        List<PolicyChunk> chunks;
        string? responseTenant;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetString(root, "tenant_id", out responseTenant)
                || !root.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
            {
                LogMalformed(_logger);
                return PolicySearchResult.Failed;
            }

            chunks = new List<PolicyChunk>(results.GetArrayLength());
            foreach (var result in results.EnumerateArray())
            {
                if (!TryReadChunk(result, out var chunk))
                {
                    LogMalformed(_logger);
                    return PolicySearchResult.Failed;
                }

                chunks.Add(chunk);
            }
        }
        catch (JsonException)
        {
            LogMalformed(_logger);
            return PolicySearchResult.Failed;
        }

        if (!string.Equals(responseTenant, tenantId, StringComparison.Ordinal)
            || chunks.Any(chunk => !chunk.SourcePath.StartsWith(tenantId + "/", StringComparison.Ordinal)))
        {
            LogForeignTenant(_logger);
            return PolicySearchResult.Failed;
        }

        return PolicySearchResult.Success(chunks.Take(_options.TopK).ToList());
    }

    private static bool TryReadChunk(JsonElement result, out PolicyChunk chunk)
    {
        chunk = null!;
        if (result.ValueKind != JsonValueKind.Object
            || !TryGetString(result, "content", out var content)
            || !result.TryGetProperty("similarity", out var similarityElement)
            || !result.TryGetProperty("citation", out var citation)
            || citation.ValueKind != JsonValueKind.Object
            || !TryGetString(citation, "document_id", out var documentId)
            || !TryGetString(citation, "title", out var title)
            || !TryGetString(citation, "section", out var section)
            || !TryGetString(citation, "source_path", out var sourcePath)
            || !citation.TryGetProperty("chunk_index", out var chunkIndexElement)
            || chunkIndexElement.ValueKind != JsonValueKind.Number
            || !chunkIndexElement.TryGetInt32(out var chunkIndex))
        {
            return false;
        }

        double? similarity;
        switch (similarityElement.ValueKind)
        {
            case JsonValueKind.Null:
                similarity = null;
                break;
            case JsonValueKind.Number when similarityElement.TryGetDouble(out var value) && double.IsFinite(value):
                similarity = value;
                break;
            default:
                return false;
        }

        chunk = new PolicyChunk(content, similarity, documentId, title, section, sourcePath, chunkIndex);
        return true;
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        if (element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString()!;
            return true;
        }

        value = null!;
        return false;
    }

    private sealed record SearchRequest(
        [property: JsonPropertyName("tenant_id")] string TenantId,
        [property: JsonPropertyName("query")] string Query,
        [property: JsonPropertyName("top_k")] int TopK);

    [LoggerMessage(Level = LogLevel.Warning, Message = "RAG search failed with status {StatusCode}")]
    private static partial void LogFailedStatus(ILogger logger, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "RAG search did not respond in time")]
    private static partial void LogTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "RAG search failed with {ExceptionType}")]
    private static partial void LogFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "RAG search returned a malformed response")]
    private static partial void LogMalformed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "RAG search returned a response or a result for another tenant; it was discarded")]
    private static partial void LogForeignTenant(ILogger logger);
}
