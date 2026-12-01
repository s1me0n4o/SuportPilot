namespace SupportPilot.AgentWorker.Retrieval;

/// <summary>
/// Searches one tenant's policy and FAQ chunks. The tenant always comes from the stored ticket row, never from the
/// model.
/// </summary>
public interface IPolicySearchClient
{
    /// <summary>
    /// Runs one search. Every failure (HTTP status, timeout, transport, malformed or foreign-tenant response) becomes
    /// <see cref="PolicySearchResult.Failed"/>; only cancellation of <paramref name="cancellationToken"/> throws.
    /// </summary>
    Task<PolicySearchResult> SearchAsync(string tenantId, string query, CancellationToken cancellationToken);
}

/// <summary>
/// One retrieved chunk. <see cref="Content"/>, <see cref="Title"/> and <see cref="Section"/> are untrusted document
/// text. <see cref="Similarity"/> is the cosine similarity to the query, or null for a chunk only lexical search found.
/// </summary>
public sealed record PolicyChunk(
    string Content,
    double? Similarity,
    string DocumentId,
    string Title,
    string Section,
    string SourcePath,
    int ChunkIndex);

/// <summary>A successful search with its chunks in rank order, or a failure.</summary>
public sealed class PolicySearchResult
{
    public static readonly PolicySearchResult Failed = new(false, []);

    private PolicySearchResult(bool succeeded, IReadOnlyList<PolicyChunk> chunks)
    {
        Succeeded = succeeded;
        Chunks = chunks;
    }

    public bool Succeeded { get; }

    /// <summary>The chunks in rank order; empty on failure.</summary>
    public IReadOnlyList<PolicyChunk> Chunks { get; }

    public static PolicySearchResult Success(IReadOnlyList<PolicyChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        return new PolicySearchResult(true, chunks);
    }
}
