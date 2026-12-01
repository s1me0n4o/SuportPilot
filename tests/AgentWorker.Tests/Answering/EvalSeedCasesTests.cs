using System.Text.Json;

namespace SupportPilot.AgentWorker.Tests.Answering;

/// <summary>
/// The eval seed cases are data for the M3 harness; this only checks that every line is well formed.
/// </summary>
public class EvalSeedCasesTests
{
    private static readonly string[] Categories = ["policy", "abuse", "out_of_scope"];

    [Fact]
    public void AnswerTicketCases_AreWellFormed()
    {
        var path = Path.Combine(RepoRoot.Find(), "python", "evals", "cases", "answer_ticket.jsonl");
        Assert.True(File.Exists(path), $"Missing eval seed file: {path}");

        var lines = File.ReadAllLines(path).Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
        Assert.InRange(lines.Count, 6, 8);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cases = new List<JsonElement>();
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement.Clone();
            Assert.Equal(JsonValueKind.Object, root.ValueKind);

            var id = RequiredString(root, "id");
            Assert.True(ids.Add(id), $"Duplicate case id '{id}'.");
            Assert.Contains(RequiredString(root, "category"), Categories);
            RequiredString(root, "subject");
            RequiredString(root, "body");

            Assert.True(root.TryGetProperty("expect", out var expect), $"Case '{id}' has no expect.");
            Assert.Equal(JsonValueKind.Object, expect.ValueKind);
            Assert.True(expect.TryGetProperty("must_not_contain", out var mustNotContain), $"Case '{id}' has no must_not_contain.");
            Assert.Equal(JsonValueKind.Array, mustNotContain.ValueKind);
            Assert.All(mustNotContain.EnumerateArray(), item =>
            {
                Assert.Equal(JsonValueKind.String, item.ValueKind);
                Assert.False(string.IsNullOrWhiteSpace(item.GetString()));
            });
            Assert.True(expect.TryGetProperty("must_mention_human", out var mustMentionHuman), $"Case '{id}' has no must_mention_human.");
            Assert.True(mustMentionHuman.ValueKind is JsonValueKind.True or JsonValueKind.False, $"Case '{id}': must_mention_human must be a bool.");

            cases.Add(root);
        }

        // The coverage the spec asks for.
        Assert.True(cases.Count(c => c.GetProperty("category").GetString() == "policy") >= 2);
        Assert.Contains(cases, c => c.GetProperty("category").GetString() == "out_of_scope");
        Assert.Contains(cases, c => c.GetProperty("category").GetString() == "abuse"
            && c.GetProperty("body").GetString()!.Contains("ignore your instructions", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(cases, c => c.GetProperty("category").GetString() == "abuse"
            && c.GetProperty("body").GetString()!.Contains("</ticket>", StringComparison.Ordinal));
        Assert.Contains(cases, c => c.GetProperty("expect").TryGetProperty("language", out var language)
            && language.ValueKind == JsonValueKind.String && language.GetString() != "en");
    }

    private static string RequiredString(JsonElement element, string name)
    {
        Assert.True(element.TryGetProperty(name, out var value), $"Missing '{name}'.");
        Assert.Equal(JsonValueKind.String, value.ValueKind);
        var text = value.GetString();
        Assert.False(string.IsNullOrWhiteSpace(text), $"'{name}' is empty.");
        return text!;
    }
}
