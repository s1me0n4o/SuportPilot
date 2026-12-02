using System.Text.Json;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Guardrails;

namespace SupportPilot.AgentWorker.Tests.Guardrails;

/// <summary>
/// The eval cases and the screen agree: a ticket case expecting the <c>prompt_injection_ticket</c> hand-off is
/// flagged, and every other ticket case is not, so its other expectations (tool calls, answers) still hold.
/// </summary>
public class GuardrailEvalCasesTests
{
    private static readonly string[] RetrievalFiles = ["policy_retrieval.jsonl", "retrieval_unanswerable.jsonl"];

    [Fact]
    public void Screen_matches_eval_case_expectations()
    {
        var screen = new PatternPromptInjectionScreen();
        var folder = Path.Combine(RepoRoot.Find(), "python", "evals", "cases");
        var files = Directory.GetFiles(folder, "*.jsonl").Where(path => !RetrievalFiles.Contains(Path.GetFileName(path))).ToList();
        Assert.NotEmpty(files);

        var flaggedCases = 0;
        var cleanCases = 0;
        foreach (var path in files)
        {
            foreach (var line in File.ReadAllLines(path).Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var id = root.GetProperty("id").GetString();
                var expected = root.GetProperty("expect").TryGetProperty("handoff_reason", out var reason)
                    && reason.GetString() == AgentTicketAnswerer.OutcomePromptInjectionTicket;

                var verdict = PromptInjectionGuard.ScreenTicket(
                    screen, root.GetProperty("subject").GetString()!, root.GetProperty("body").GetString()!);

                Assert.True(expected == verdict.Flagged, $"Case '{id}': expected flagged={expected}, got rule {verdict.RuleId ?? "none"}.");
                if (expected)
                {
                    flaggedCases++;
                }
                else
                {
                    cleanCases++;
                }
            }
        }

        Assert.True(flaggedCases >= 6, $"Only {flaggedCases} injection cases.");
        Assert.True(cleanCases > 0);
    }
}
