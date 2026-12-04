namespace SupportPilot.Shared.Refunds;

/// <summary>
/// Status of a refund request. Stored in the database as the enum name. A request starts
/// <see cref="Pending"/> and a human approver moves it once to <see cref="Approved"/> or <see cref="Rejected"/>. The
/// refund executor then moves an Approved request once to <see cref="Executed"/> (the payments were refunded) or
/// <see cref="Failed"/> (the backend refused the refund), or gives up on it as <see cref="DeadLettered"/>.
/// </summary>
public enum RefundRequestStatus
{
    Pending,
    Approved,
    Rejected,
    Executed,
    Failed,

    /// <summary>
    /// The executor gave up after <c>MaxAttempts</c> attempts without a recorded backend result: the outcome is
    /// unknown (the backend may have refunded before a timeout), so a human must check the backend.
    /// </summary>
    DeadLettered,
}

public static class RefundRequestStatusText
{
    /// <summary>
    /// Parses a stored status. Only an exact member name is accepted: numbers, other casing and
    /// unknown names throw, so a corrupt row fails loudly instead of becoming an undefined value.
    /// </summary>
    public static RefundRequestStatus Parse(string value)
    {
        foreach (var status in Enum.GetValues<RefundRequestStatus>())
        {
            if (string.Equals(status.ToString(), value, StringComparison.Ordinal))
            {
                return status;
            }
        }

        throw new FormatException("The stored refund request status is not a known RefundRequestStatus.");
    }
}
