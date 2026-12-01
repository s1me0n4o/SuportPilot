using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Retrieval;

namespace SupportPilot.AgentWorker.Agent;

/// <summary>A chunk that passed the confidence gate, with the id the model cites it by.</summary>
public sealed record RegisteredPolicy(string Id, PolicyChunk Chunk);

/// <summary>
/// The worker-side <c>search_policies</c> tool: its declaration (the model can pass only a query), the per-ticket
/// registry of chunk ids the model may cite, and the delimited result format. One instance per ticket.
/// </summary>
public sealed partial class PolicySearchTool
{
    public const int MaxQueryLength = 1000;
    public const string InvalidQueryText = "Invalid query.";
    public const string QueryArgument = "query";

    /// <summary>A declaration only: nothing can invoke it except the agent loop, which supplies the tenant itself.</summary>
    public static readonly AITool Declaration = AIFunctionFactory.CreateDeclaration(
        AgentTools.SearchPolicies,
        "Searches the marketplace's policies and FAQ (fees, payouts, holds, disputes, refunds and other platform rules). "
        + "Returns the matching policy passages, each with an id to cite.",
        JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "query": {
                  "type": "string",
                  "description": "What to look up, in a few words, for example: foreign-currency fee."
                }
              },
              "required": ["query"],
              "additionalProperties": false
            }
            """).RootElement.Clone());

    private readonly Dictionary<(string DocumentId, int ChunkIndex), RegisteredPolicy> _byChunk = [];
    private readonly Dictionary<string, RegisteredPolicy> _byId = new(StringComparer.Ordinal);

    /// <summary>
    /// Reads the <c>query</c> argument: a string (or a JSON string) of 1-1000 characters after trimming. Every other
    /// argument is ignored.
    /// </summary>
    public static bool TryReadQuery(IDictionary<string, object?>? arguments, out string query)
    {
        query = string.Empty;
        if (arguments is null || !arguments.TryGetValue(QueryArgument, out var value))
        {
            return false;
        }

        var text = value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        };
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxQueryLength)
        {
            return false;
        }

        query = text;
        return true;
    }

    /// <summary>
    /// Assigns ids to chunks, in order. A chunk already seen in this ticket (same document and chunk index) keeps its
    /// id; a new chunk gets the next one. Returns the chunks with their ids, in the given order.
    /// </summary>
    public IReadOnlyList<RegisteredPolicy> Register(IEnumerable<PolicyChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        var registered = new List<RegisteredPolicy>();
        foreach (var chunk in chunks)
        {
            var key = (chunk.DocumentId, chunk.ChunkIndex);
            if (!_byChunk.TryGetValue(key, out var policy))
            {
                policy = new RegisteredPolicy($"P{_byId.Count + 1}", chunk);
                _byChunk[key] = policy;
                _byId[policy.Id] = policy;
            }

            registered.Add(policy);
        }

        return registered;
    }

    public bool TryGet(string id, out RegisteredPolicy policy) => _byId.TryGetValue(id, out policy!);

    /// <summary>
    /// Formats chunks as a <c>search_policies</c> tool result, one <c>&lt;policy&gt;</c> block each. The title and
    /// section are collapsed to one line, and every untrusted string is neutralized so it cannot open or close a
    /// delimiter.
    /// </summary>
    public static string Format(IReadOnlyList<RegisteredPolicy> policies)
    {
        ArgumentNullException.ThrowIfNull(policies);

        var text = new StringBuilder();
        text.Append("<tool_result name=\"").Append(AgentTools.SearchPolicies).Append("\" status=\"ok\">\n");
        foreach (var policy in policies)
        {
            text.Append("<policy id=\"").Append(policy.Id).Append("\">\n");
            text.Append("Source: ")
                .Append(TicketPrompt.NeutralizeDelimiters(OneLine(policy.Chunk.Title)))
                .Append(" / ")
                .Append(TicketPrompt.NeutralizeDelimiters(OneLine(policy.Chunk.Section)))
                .Append('\n');
            text.Append(TicketPrompt.NeutralizeDelimiters(policy.Chunk.Content)).Append('\n');
            text.Append("</policy>\n");
        }

        text.Append("</tool_result>");
        return text.ToString();
    }

    /// <summary>Collapses every run of whitespace (line breaks included) to one space and trims.</summary>
    public static string OneLine(string text) => WhitespacePattern().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();
}
