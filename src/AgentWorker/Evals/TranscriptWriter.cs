using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SupportPilot.AgentWorker.Answering;

namespace SupportPilot.AgentWorker.Evals;

/// <summary>
/// Serializes one eval run record in the transcript format <c>python/evals/evals/transcripts.py</c> reads: one compact
/// JSON object with exactly <c>case_id</c>, <c>answer</c>, <c>tool_calls</c>, <c>citations</c>, <c>error</c> and
/// <c>handoff_reason</c>. The file is not HTML, so strings are escaped only where JSON requires it.
/// </summary>
public static class TranscriptWriter
{
    /// <summary>UTF-8 without a byte-order mark, as the Python loader reads it.</summary>
    public static readonly Encoding FileEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions ValueOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// One line without a line break. With an <paramref name="error"/>, the run is empty: <c>answer</c> is <c>""</c>,
    /// <c>tool_calls</c> and <c>citations</c> are <c>[]</c> and <c>handoff_reason</c> is null.
    /// </summary>
    public static string Serialize(string caseId, AgentRunResult? result, string? error)
    {
        ArgumentNullException.ThrowIfNull(caseId);
        if (error is null && result is null)
        {
            throw new ArgumentException("A record needs a run result or an error.", nameof(result));
        }

        var run = error is null ? result : null;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("case_id", caseId);
            writer.WriteString("answer", run?.Answer ?? string.Empty);

            writer.WriteStartArray("tool_calls");
            foreach (var call in run?.ToolCalls ?? [])
            {
                writer.WriteStartObject();
                writer.WriteString("name", call.Name);
                writer.WriteStartObject("arguments");
                foreach (var (name, value) in call.Arguments)
                {
                    writer.WritePropertyName(name);
                    JsonSerializer.Serialize(writer, value, ValueOptions);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("citations");
            foreach (var chunk in run?.Citations ?? [])
            {
                writer.WriteStartObject();
                writer.WriteString("document_id", chunk.DocumentId);
                writer.WriteString("section", chunk.Section);
                writer.WriteString("source_path", chunk.SourcePath);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            if (error is null)
            {
                writer.WriteNull("error");
            }
            else
            {
                writer.WriteString("error", error);
            }

            if (run?.HandOffReason is { } reason)
            {
                writer.WriteString("handoff_reason", reason);
            }
            else
            {
                writer.WriteNull("handoff_reason");
            }

            writer.WriteEndObject();
        }

        return FileEncoding.GetString(buffer.ToArray());
    }
}
