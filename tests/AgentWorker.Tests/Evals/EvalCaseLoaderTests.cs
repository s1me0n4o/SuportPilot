using System.Text.Json;
using SupportPilot.AgentWorker.Evals;

namespace SupportPilot.AgentWorker.Tests.Evals;

public class EvalCaseLoaderTests
{
    private const string Secret = "LINE-TEXT-SECRET";

    private static string RepoCasesDir => Path.Combine(RepoRoot.Find(), "python", "evals", "cases");

    [Fact]
    public void RepoCases_LoadAllTicketCasesInOrder()
    {
        // Counted independently of the loader: every non-blank line of the non-retrieval files, in file-name order.
        var ticketFiles = Directory.GetFiles(RepoCasesDir, "*.jsonl")
            .Select(Path.GetFileName)
            .Where(name => name is not (EvalCaseLoader.RetrievalPositiveFile or EvalCaseLoader.RetrievalNegativeFile))
            .Order(StringComparer.Ordinal)
            .ToList();
        var expectedIds = ticketFiles
            .SelectMany(name => File.ReadAllLines(Path.Combine(RepoCasesDir, name!)))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("id").GetString())
            .ToList();
        var retrievalIds = new[] { EvalCaseLoader.RetrievalPositiveFile, EvalCaseLoader.RetrievalNegativeFile }
            .SelectMany(name => File.ReadAllLines(Path.Combine(RepoCasesDir, name)))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("id").GetString())
            .ToList();

        var cases = EvalCaseLoader.Load(RepoCasesDir);

        Assert.True(cases.Count >= 55, $"Expected at least 55 ticket cases, got {cases.Count}.");
        Assert.Equal(expectedIds.Count, cases.Count);
        Assert.Equal(expectedIds, cases.Select(c => c.Id));
        Assert.Equal("agent-payment-on-hold-from-data", cases[0].Id);
        Assert.Equal(expectedIds[^1], cases[^1].Id);
        Assert.NotEmpty(retrievalIds);
        Assert.DoesNotContain(cases, c => retrievalIds.Contains(c.Id));
        Assert.All(cases, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Subject));
            Assert.False(string.IsNullOrWhiteSpace(c.Body));
        });
    }

    [Fact]
    public void Load_ReadsFieldsSkipsBlankLinesAndOrdersFilesOrdinally()
    {
        using var folder = new TempFolder();
        folder.Write("b.jsonl", EvalCaseLines.Case("b-1"), "", "   ", EvalCaseLines.Case("b-2", "globex", "usr-2002", "Subject ✓", "Body"));
        folder.Write("Z.jsonl", EvalCaseLines.Case("upper-1"));
        folder.Write("a.jsonl", EvalCaseLines.Case("a-1"));
        folder.Write(EvalCaseLoader.RetrievalPositiveFile, "not json at all");
        folder.Write(EvalCaseLoader.RetrievalNegativeFile, "not json at all");
        folder.Write("notes.txt", "not json at all");

        var cases = EvalCaseLoader.Load(folder.Path);

        Assert.Equal(["upper-1", "a-1", "b-1", "b-2"], cases.Select(c => c.Id));
        Assert.Equal(new EvalCase("b-2", "globex", "usr-2002", "Subject ✓", "Body"), cases[3]);
    }

    public static TheoryData<string, string> InvalidInputs => new()
    {
        { "missing-folder", "does not exist" },
        { "empty", "has no ticket case" },
        { "only-retrieval", "has no ticket case" },
        { "invalid-json", "cases.jsonl:2: invalid JSON" },
        { "not-object", "cases.jsonl:2: the line is not a JSON object" },
        { "missing-id", "cases.jsonl:2: id: missing" },
        { "missing-body", "cases.jsonl:2: body: missing" },
        { "blank-subject", "cases.jsonl:2: subject: must be a non-blank string" },
        { "number-requester", "cases.jsonl:2: requester_id: must be a non-blank string" },
        { "invalid-tenant", "cases.jsonl:2: tenant_id: must be a lowercase tenant slug" },
        { "invalid-requester", "cases.jsonl:2: requester_id: must be a valid requester id" },
        { "duplicate-id", "cases.jsonl:2: id: duplicate id" },
        { "duplicate-across-files", "z.jsonl:1: id: duplicate id" },
    };

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public void InvalidInput_Throws(string kind, string expected)
    {
        using var folder = new TempFolder();
        var first = EvalCaseLines.Case("ok-1");
        var secretCase = (Dictionary<string, object?> fields) =>
        {
            fields.TryAdd("subject", Secret);
            fields.TryAdd("body", Secret);
            return JsonSerializer.Serialize(fields);
        };
        var casesDir = folder.Path;
        switch (kind)
        {
            case "missing-folder":
                casesDir = Path.Combine(folder.Path, "missing");
                break;
            case "empty":
                break;
            case "only-retrieval":
                folder.Write(EvalCaseLoader.RetrievalPositiveFile, first);
                break;
            case "invalid-json":
                folder.Write("cases.jsonl", first, "{\"id\": \"" + Secret);
                break;
            case "not-object":
                folder.Write("cases.jsonl", first, "[\"" + Secret + "\"]");
                break;
            case "missing-id":
                folder.Write("cases.jsonl", first, secretCase(new() { ["tenant_id"] = "acme", ["requester_id"] = "usr-1" }));
                break;
            case "missing-body":
                folder.Write("cases.jsonl", first, JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["id"] = "x", ["tenant_id"] = "acme", ["requester_id"] = "usr-1", ["subject"] = Secret,
                }));
                break;
            case "blank-subject":
                folder.Write("cases.jsonl", first, secretCase(new() { ["id"] = "x", ["tenant_id"] = "acme", ["requester_id"] = "usr-1", ["subject"] = "  " }));
                break;
            case "number-requester":
                folder.Write("cases.jsonl", first, secretCase(new() { ["id"] = "x", ["tenant_id"] = "acme", ["requester_id"] = 42 }));
                break;
            case "invalid-tenant":
                folder.Write("cases.jsonl", first, EvalCaseLines.Case("x", tenantId: "ACME-" + Secret, body: Secret));
                break;
            case "invalid-requester":
                folder.Write("cases.jsonl", first, EvalCaseLines.Case("x", requesterId: "usr 1 " + Secret, body: Secret));
                break;
            case "duplicate-id":
                folder.Write("cases.jsonl", first, EvalCaseLines.Case("ok-1", body: Secret));
                break;
            case "duplicate-across-files":
                folder.Write("cases.jsonl", first);
                folder.Write("z.jsonl", EvalCaseLines.Case("ok-1", body: Secret));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        var exception = Assert.Throws<EvalCaseException>(() => EvalCaseLoader.Load(casesDir));

        Assert.Contains(expected, exception.Message);
        Assert.DoesNotContain(Secret, exception.Message);
    }
}
