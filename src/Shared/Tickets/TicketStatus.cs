namespace SupportPilot.Shared.Tickets;

/// <summary>
/// Lifecycle status of a ticket. Stored in the database as the enum name.
/// </summary>
public enum TicketStatus
{
    Pending,
    Answered,
}

public static class TicketStatusText
{
    /// <summary>
    /// Parses a stored status. Only an exact member name is accepted: numbers, other casing and
    /// unknown names throw, so a corrupt row fails loudly instead of becoming an undefined value.
    /// </summary>
    public static TicketStatus Parse(string value)
    {
        foreach (var status in Enum.GetValues<TicketStatus>())
        {
            if (string.Equals(status.ToString(), value, StringComparison.Ordinal))
            {
                return status;
            }
        }

        throw new FormatException("The stored ticket status is not a known TicketStatus.");
    }
}
