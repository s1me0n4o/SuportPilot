using System.Text.RegularExpressions;

namespace SupportPilot.AgentWorker.Agent;

/// <summary>
/// The tenant and requester an McpServer process works for. Both come from the stored ticket row, never from the
/// queue message or the model.
/// </summary>
public sealed partial record AgentTicketContext(string TenantId, string RequesterId)
{
    public const int MaxRequesterIdLength = 100;

    public static bool IsValidTenantId(string? tenantId) =>
        !string.IsNullOrEmpty(tenantId) && TenantIdPattern().IsMatch(tenantId);

    public static bool IsValidRequesterId(string? requesterId) =>
        !string.IsNullOrEmpty(requesterId)
        && requesterId.Length <= MaxRequesterIdLength
        && RequesterIdPattern().IsMatch(requesterId);

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> when a value breaks the McpServer's ticket-context rules.
    /// The message never contains the value.
    /// </summary>
    public static void Validate(AgentTicketContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!IsValidTenantId(context.TenantId))
        {
            throw new InvalidOperationException("The stored ticket's tenant id is not a valid tenant slug.");
        }

        if (!IsValidRequesterId(context.RequesterId))
        {
            throw new InvalidOperationException("The stored ticket's requester id is not a valid requester id.");
        }
    }

    // The same rules as McpServer/Context/TicketContextOptions.cs, copied so that the worker does not reference the
    // McpServer. \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TenantIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._@:-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RequesterIdPattern();
}
