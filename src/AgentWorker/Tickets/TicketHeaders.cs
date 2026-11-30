using System.Text;
using RabbitMQ.Client;

namespace SupportPilot.AgentWorker.Tickets;

/// <summary>
/// Message headers the AgentWorker reads and writes when it retries or dead-letters a ticket.
/// </summary>
public static class TicketHeaders
{
    /// <summary>
    /// 1-based handler attempt number, published as an <see cref="int"/>.
    /// </summary>
    public const string Attempt = "x-supportpilot-attempt";

    public const string DeadLetterReason = "x-supportpilot-dead-letter-reason";
    public const string ReasonInvalidMessage = "invalid-message";
    public const string ReasonMaxAttempts = "max-attempts-exceeded";

    /// <summary>
    /// The failing exception's full type name, or <see cref="ErrorTypeTimeout"/>. Never an exception message.
    /// </summary>
    public const string ErrorType = "x-supportpilot-error-type";
    public const string ErrorTypeTimeout = "timeout";

    /// <summary>
    /// Reads <see cref="Attempt"/>. Missing, unparseable or non-positive values give 1;
    /// values above <see cref="int.MaxValue"/> are clamped.
    /// </summary>
    public static int ReadAttempt(IReadOnlyBasicProperties properties)
    {
        if (properties.Headers is null || !properties.Headers.TryGetValue(Attempt, out var value))
        {
            return 1;
        }

        long? attempt = value switch
        {
            int i => i,
            long l => l,
            byte[] bytes => ParseDigits(bytes),
            _ => null,
        };

        return attempt switch
        {
            null or < 1 => 1,
            > int.MaxValue => int.MaxValue,
            _ => (int)attempt.Value,
        };
    }

    /// <summary>
    /// Copies the properties and headers for a republish, without the broker-owned death headers.
    /// </summary>
    public static BasicProperties CopyForRepublish(IReadOnlyBasicProperties properties)
    {
        var headers = new Dictionary<string, object?>();
        if (properties.Headers is not null)
        {
            foreach (var (key, value) in properties.Headers)
            {
                if (!IsBrokerDeathHeader(key))
                {
                    headers[key] = value;
                }
            }
        }

        return new BasicProperties
        {
            MessageId = properties.MessageId,
            ContentType = properties.ContentType,
            Type = properties.Type,
            Persistent = true,
            Headers = headers,
        };
    }

    private static bool IsBrokerDeathHeader(string key) =>
        key == "x-death"
        || key.StartsWith("x-first-death-", StringComparison.Ordinal)
        || key.StartsWith("x-last-death-", StringComparison.Ordinal);

    private static long? ParseDigits(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        foreach (var b in bytes)
        {
            if (b is < (byte)'0' or > (byte)'9')
            {
                return null;
            }
        }

        // All digits: anything too large for a long is clamped later anyway.
        return long.TryParse(Encoding.UTF8.GetString(bytes), out var parsed) ? parsed : long.MaxValue;
    }
}
