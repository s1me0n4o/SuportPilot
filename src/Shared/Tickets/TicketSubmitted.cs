using System.Text.Json;

namespace SupportPilot.Shared.Tickets;

/// <summary>
/// Message published by the Gateway when a ticket is accepted, consumed by the AgentWorker.
/// </summary>
public sealed record TicketSubmitted(
    Guid TicketId,
    string TenantId,
    string RequesterId,
    string Subject,
    string Body,
    DateTimeOffset CreatedAt)
{
    public static JsonSerializerOptions JsonOptions { get; } = CreateJsonOptions();

    public byte[] ToUtf8Json() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);

    public static TicketSubmitted FromUtf8Json(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize<TicketSubmitted>(json, JsonOptions)
        ?? throw new JsonException("The message body was null.");

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
