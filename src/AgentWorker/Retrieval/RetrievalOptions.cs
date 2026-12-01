namespace SupportPilot.AgentWorker.Retrieval;

/// <summary>
/// The RAG search service the worker retrieves policy chunks from (section <c>Retrieval</c>). The service token never
/// goes in an appsettings file: supply it through user secrets or the <c>Retrieval__ServiceToken</c> environment
/// variable.
/// </summary>
public sealed class RetrievalOptions
{
    public const string SectionName = "Retrieval";
    public const int DefaultTopK = 5;
    public const int MinTopK = 1;
    public const int MaxAllowedTopK = 20;
    public const double DefaultMinSimilarity = 0.5;
    public const int MinServiceTokenLength = 32;
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The RAG service's base URI. Absolute <c>https</c>, or <c>http</c> to a loopback host only.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The bearer token for <c>POST /search</c>, at least 32 characters.</summary>
    public string? ServiceToken { get; set; }

    /// <summary>The most chunks one search returns, 1-20.</summary>
    public int TopK { get; set; } = DefaultTopK;

    /// <summary>
    /// The confidence gate: only chunks whose cosine similarity to the query is at least this value reach the model.
    /// Greater than 0 and at most 1.
    /// </summary>
    public double MinSimilarity { get; set; } = DefaultMinSimilarity;

    /// <summary>The limit for one search request. Must be positive and below <c>TicketConsumer:HandlerTimeout</c>.</summary>
    public TimeSpan RequestTimeout { get; set; } = DefaultRequestTimeout;

    /// <summary>True for an absolute <c>https</c> URI, or an absolute <c>http</c> URI whose host is loopback.</summary>
    public static bool IsAllowedBaseUrl(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    /// <summary>True for an absolute <c>http</c> or <c>https</c> URI.</summary>
    public static bool IsHttpUrl(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>The <c>POST /search</c> endpoint under <paramref name="baseUrl"/>, keeping any base path.</summary>
    public static Uri SearchUri(string baseUrl) => new(baseUrl.TrimEnd('/') + "/search", UriKind.Absolute);
}
