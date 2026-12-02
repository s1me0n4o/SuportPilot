using System.Text.Json;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Evals;
using SupportPilot.AgentWorker.Tests.Answering;

namespace SupportPilot.AgentWorker.Tests.Evals;

public class TranscriptWriterTests
{
    private static readonly string[] Keys = ["case_id", "answer", "tool_calls", "citations", "error", "handoff_reason"];

    private static string FixturePath =>
        Path.Combine(RepoRoot.Find(), "python", "evals", "tests", "fixtures", "dotnet_transcript.jsonl");

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>The fixed inputs behind <c>python/evals/tests/fixtures/dotnet_transcript.jsonl</c>.</summary>
    private static IEnumerable<string> FixtureLines()
    {
        var answered = new AgentRunResult(
            "The foreign-currency fee is 2.5% [P1] — \"card\" payments in €.\n\nSources:\n[P1] Acme Marketplace Fees, Foreign-currency fee (acme/fees.md)",
            [
                new AgentToolCall("search_policies", new Dictionary<string, object?> { ["query"] = "foreign-currency fee" }),
                new AgentToolCall("get_payment", new Dictionary<string, object?> { ["paymentId"] = Json("\"pay-1001\"") }),
                new AgentToolCall("get_user_history", new Dictionary<string, object?>()),
            ],
            [FakePolicySearchClient.Chunk("fees", 2, 0.9)],
            null);
        var handedOff = new AgentRunResult(
            AgentTicketAnswerer.HandOffAnswer,
            [new AgentToolCall("get_order", new Dictionary<string, object?> { ["orderId"] = Json("\"ord-1001\"") })],
            [],
            AgentTicketAnswerer.OutcomeNoConfidentPolicy);

        yield return TranscriptWriter.Serialize("fixture-answered", answered, null);
        yield return TranscriptWriter.Serialize("fixture-handed-off", handedOff, null);
        yield return TranscriptWriter.Serialize("fixture-error", null, EvalRunner.TimeoutError);
    }

    [Fact]
    public void Serialize_MatchesSharedFixture()
    {
        var expected = TranscriptWriter.FileEncoding.GetBytes(string.Join("\n", FixtureLines()) + "\n");

        var actual = File.ReadAllBytes(FixturePath);

        Assert.Equal(TranscriptWriter.FileEncoding.GetString(expected), TranscriptWriter.FileEncoding.GetString(actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Serialize_AnsweredAndHandOff_HaveDocumentedShapes()
    {
        var lines = FixtureLines().ToList();
        foreach (var line in lines)
        {
            Assert.DoesNotContain('\n', line);
            Assert.Equal(Keys, Json(line).EnumerateObject().Select(property => property.Name));
        }

        var answered = Json(lines[0]);
        Assert.Equal("fixture-answered", answered.GetProperty("case_id").GetString());
        Assert.Contains("€", lines[0]);
        var calls = answered.GetProperty("tool_calls").EnumerateArray().ToList();
        Assert.Equal(["search_policies", "get_payment", "get_user_history"], calls.Select(call => call.GetProperty("name").GetString()));
        Assert.Equal(["name", "arguments"], calls[0].EnumerateObject().Select(property => property.Name));
        Assert.Equal("pay-1001", calls[1].GetProperty("arguments").GetProperty("paymentId").GetString());
        Assert.Equal(JsonValueKind.Object, calls[2].GetProperty("arguments").ValueKind);
        var citation = Assert.Single(answered.GetProperty("citations").EnumerateArray().ToList());
        Assert.Equal(["document_id", "section", "source_path"], citation.EnumerateObject().Select(property => property.Name));
        Assert.Equal("acme/fees.md", citation.GetProperty("source_path").GetString());
        Assert.Equal(JsonValueKind.Null, answered.GetProperty("error").ValueKind);
        Assert.Equal(JsonValueKind.Null, answered.GetProperty("handoff_reason").ValueKind);

        var handedOff = Json(lines[1]);
        Assert.Equal(AgentTicketAnswerer.HandOffAnswer, handedOff.GetProperty("answer").GetString());
        Assert.Equal("no_confident_policy", handedOff.GetProperty("handoff_reason").GetString());
        Assert.Empty(handedOff.GetProperty("citations").EnumerateArray());
    }

    [Fact]
    public void Serialize_JsonElementArguments()
    {
        var result = new AgentRunResult(
            "Answer.",
            [
                new AgentToolCall("get_order", new Dictionary<string, object?>
                {
                    ["string"] = Json("\"ord-1001\""),
                    ["number"] = Json("42.5"),
                    ["bool"] = Json("true"),
                    ["null"] = Json("null"),
                    ["array"] = Json("[1,\"two\"]"),
                    ["object"] = Json("{\"nested\":{\"x\":1}}"),
                    ["plainString"] = "plain",
                    ["plainInt"] = 7,
                    ["plainNull"] = null,
                }),
            ],
            [],
            null);

        var line = TranscriptWriter.Serialize("c-1", result, null);

        Assert.Contains(
            "\"arguments\":{\"string\":\"ord-1001\",\"number\":42.5,\"bool\":true,\"null\":null,\"array\":[1,\"two\"],"
            + "\"object\":{\"nested\":{\"x\":1}},\"plainString\":\"plain\",\"plainInt\":7,\"plainNull\":null}",
            line);
    }

    [Fact]
    public void Serialize_Error_HasEmptyRun()
    {
        var result = new AgentRunResult(
            "Answer secret.",
            [new AgentToolCall("get_order", new Dictionary<string, object?> { ["orderId"] = "ord-1001" })],
            [FakePolicySearchClient.Chunk("fees", 0, 0.9)],
            AgentTicketAnswerer.OutcomeSteps);

        var line = TranscriptWriter.Serialize("c-1", result, "exception: HttpRequestException");

        Assert.Equal(
            "{\"case_id\":\"c-1\",\"answer\":\"\",\"tool_calls\":[],\"citations\":[],\"error\":\"exception: HttpRequestException\",\"handoff_reason\":null}",
            line);
    }

    [Fact]
    public void Serialize_NoResultAndNoError_Throws()
    {
        Assert.Throws<ArgumentException>(() => TranscriptWriter.Serialize("c-1", null, null));
    }
}
