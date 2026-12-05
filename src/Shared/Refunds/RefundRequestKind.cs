namespace SupportPilot.Shared.Refunds;

/// <summary>
/// What a refund request takes back. Stored in the database as <c>refund</c> or <c>clawback</c>
/// (<see cref="RefundRequestKindText"/>). Decided by the McpServer from the live records, never by the model, and never
/// changed after the request is stored.
/// </summary>
public enum RefundRequestKind
{
    /// <summary>Payments the platform still holds (pending or on hold).</summary>
    Refund,

    /// <summary>
    /// Payments already released to the freelancer, taken back while a dispute on the order is open. Always needs two
    /// different approvers.
    /// </summary>
    Clawback,
}

public static class RefundRequestKindText
{
    public const string Refund = "refund";
    public const string Clawback = "clawback";

    /// <summary>The stored text of a kind: <c>refund</c> or <c>clawback</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a defined kind.</exception>
    public static string ToStored(RefundRequestKind kind) => kind switch
    {
        RefundRequestKind.Refund => Refund,
        RefundRequestKind.Clawback => Clawback,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown refund request kind."),
    };

    /// <summary>
    /// Parses a stored kind. Only the exact strings <c>refund</c> and <c>clawback</c> are accepted: other casing,
    /// numbers and unknown names throw, so a corrupt row fails loudly instead of becoming an undefined value.
    /// </summary>
    public static RefundRequestKind Parse(string value) => value switch
    {
        Refund => RefundRequestKind.Refund,
        Clawback => RefundRequestKind.Clawback,
        _ => throw new FormatException("The stored refund request kind is not a known RefundRequestKind."),
    };

    /// <summary>
    /// Parses the stored kind of the refund request <paramref name="requestId"/>, like <see cref="Parse(string)"/>. An
    /// unknown kind still throws, and the message names the request id (never the stored text) so the corrupt row is
    /// quick to find.
    /// </summary>
    public static RefundRequestKind Parse(string value, Guid requestId)
    {
        try
        {
            return Parse(value);
        }
        catch (FormatException exception)
        {
            throw new FormatException(
                $"The stored kind of refund request {requestId} is not a known RefundRequestKind.", exception);
        }
    }
}
