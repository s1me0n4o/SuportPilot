using System.Text;
using System.Text.Json;
using SupportPilot.AgentWorker.Agent;

namespace SupportPilot.AgentWorker.Evals;

/// <summary>
/// Loads the ticket cases from the eval cases folder: every <c>*.jsonl</c> file except the two retrieval files, in
/// ordinal file-name order, keeping line order and skipping blank lines. This is the same set and order as
/// <c>evals.cases.load_ticket_cases</c>. Only the fields the run needs are read; other keys are ignored.
/// </summary>
public static class EvalCaseLoader
{
    public const string RetrievalPositiveFile = "policy_retrieval.jsonl";
    public const string RetrievalNegativeFile = "retrieval_unanswerable.jsonl";

    private const string Extension = ".jsonl";

    /// <summary>Throws <see cref="EvalCaseException"/> on a missing folder, no ticket case, or an invalid line.</summary>
    public static IReadOnlyList<EvalCase> Load(string casesDir)
    {
        ArgumentNullException.ThrowIfNull(casesDir);
        if (!Directory.Exists(casesDir))
        {
            throw new EvalCaseException($"cases folder '{casesDir}' does not exist");
        }

        var files = Directory.EnumerateFiles(casesDir, "*" + Extension)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(name => name.EndsWith(Extension, StringComparison.Ordinal)
                && name != RetrievalPositiveFile
                && name != RetrievalNegativeFile)
            .Order(StringComparer.Ordinal)
            .ToList();

        var cases = new List<EvalCase>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(Path.Combine(casesDir, file), new UTF8Encoding(false, throwOnInvalidBytes: true));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                throw new EvalCaseException($"{file}: cannot read the file ({exception.GetType().Name})");
            }

            for (var index = 0; index < lines.Length; index++)
            {
                if (string.IsNullOrWhiteSpace(lines[index]))
                {
                    continue;
                }

                var evalCase = Parse(lines[index], $"{file}:{index + 1}");
                if (!seen.Add(evalCase.Id))
                {
                    throw new EvalCaseException($"{file}:{index + 1}: id: duplicate id");
                }

                cases.Add(evalCase);
            }
        }

        if (cases.Count == 0)
        {
            throw new EvalCaseException($"cases folder '{casesDir}' has no ticket case");
        }

        return cases;
    }

    private static EvalCase Parse(string line, string where)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException exception)
        {
            // The parser's message can quote the line, so only the position is reported.
            throw new EvalCaseException($"{where}: invalid JSON (at byte {(exception.BytePositionInLine ?? 0) + 1})");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new EvalCaseException($"{where}: the line is not a JSON object");
            }

            var id = RequiredString(root, "id", where);
            var tenantId = RequiredString(root, "tenant_id", where);
            var requesterId = RequiredString(root, "requester_id", where);
            var subject = RequiredString(root, "subject", where);
            var body = RequiredString(root, "body", where);
            if (!AgentTicketContext.IsValidTenantId(tenantId))
            {
                throw new EvalCaseException($"{where}: tenant_id: must be a lowercase tenant slug");
            }

            if (!AgentTicketContext.IsValidRequesterId(requesterId))
            {
                throw new EvalCaseException($"{where}: requester_id: must be a valid requester id");
            }

            return new EvalCase(id, tenantId, requesterId, subject, body);
        }
    }

    private static string RequiredString(JsonElement root, string field, string where)
    {
        if (!root.TryGetProperty(field, out var value))
        {
            throw new EvalCaseException($"{where}: {field}: missing");
        }

        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new EvalCaseException($"{where}: {field}: must be a non-blank string");
        }

        return text;
    }
}
