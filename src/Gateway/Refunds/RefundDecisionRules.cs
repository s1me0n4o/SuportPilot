using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Refunds;

/// <summary>What an approver asks for: approve or reject a refund request.</summary>
public enum RefundAction
{
    Approve,
    Reject,
}

/// <summary>The outcome of <see cref="RefundDecisionRules.Decide"/>.</summary>
public enum RefundDecisionOutcome
{
    /// <summary>The request is no longer Pending: nothing changes.</summary>
    AlreadyDecided,

    /// <summary>The request becomes Rejected.</summary>
    Rejected,

    /// <summary>This approver has already approved the request: nothing changes.</summary>
    SameApprover,

    /// <summary>The request has enough approvals and becomes Approved.</summary>
    Approved,

    /// <summary>The approval is recorded; the request stays Pending until a different approver approves it.</summary>
    AwaitingSecondApproval,

    /// <summary>The approval asks for more than the proposed amount: nothing changes.</summary>
    AmountTooHigh,

    /// <summary>The approval's amount differs from the first approval's amount: nothing changes.</summary>
    AmountDiffers,

    /// <summary>The approval asks for more than the order still has to refund: nothing changes.</summary>
    AmountExceedsRemaining,
}

/// <summary>The approval rules, shared by the store and its test fake.</summary>
public static class RefundDecisionRules
{
    /// <summary>
    /// Any approver may reject a Pending request, even after an approval. An approval completes the request once it
    /// has <paramref name="requiredApprovals"/> approvals from different approvers; the same approver cannot approve twice.
    /// Each approval approves <paramref name="requestedAmount"/>, or the full <paramref name="proposedAmount"/> when it is
    /// null: never more than the proposed amount (<see cref="RefundDecisionOutcome.AmountTooHigh"/>), and exactly
    /// <paramref name="firstApprovedAmount"/> (the first approval's amount, null before any approval) when there is one
    /// (<see cref="RefundDecisionOutcome.AmountDiffers"/>), and never more than <paramref name="remainingAmount"/>, what the
    /// order still has to refund on the request's payments (<see cref="RefundDecisionOutcome.AmountExceedsRemaining"/>;
    /// a request whose order is already fully refunded can only be rejected). <paramref name="requiredApprovals"/> comes
    /// from the proposed amount, so a partial approval never lowers it. The checks run in this order: already decided,
    /// reject, amount too high, same approver, amount differs, amount exceeds remaining. An undefined
    /// <paramref name="action"/> throws <see cref="ArgumentOutOfRangeException"/>. An approval that reaches the remaining
    /// check with a null <paramref name="remainingAmount"/> throws <see cref="ArgumentNullException"/>, so an unknown
    /// remaining amount never approves; a reject or an already decided request does not need it.
    /// </summary>
    public static RefundDecisionOutcome Decide(
        RefundRequestStatus current,
        IReadOnlyList<string> approvedBy,
        int requiredApprovals,
        RefundAction action,
        string approver,
        decimal proposedAmount,
        decimal? firstApprovedAmount,
        decimal? requestedAmount,
        decimal? remainingAmount)
    {
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "The action must be Approve or Reject.");
        }

        if (current != RefundRequestStatus.Pending)
        {
            return RefundDecisionOutcome.AlreadyDecided;
        }

        if (action == RefundAction.Reject)
        {
            return RefundDecisionOutcome.Rejected;
        }

        if (requestedAmount > proposedAmount)
        {
            return RefundDecisionOutcome.AmountTooHigh;
        }

        if (approvedBy.Contains(approver, StringComparer.Ordinal))
        {
            return RefundDecisionOutcome.SameApprover;
        }

        // An omitted amount means the full amount here too, so after a partial first approval it differs.
        var amount = requestedAmount ?? proposedAmount;
        if (firstApprovedAmount is { } first && amount != first)
        {
            return RefundDecisionOutcome.AmountDiffers;
        }

        if (remainingAmount is not { } remaining)
        {
            throw new ArgumentNullException(nameof(remainingAmount), "An approval needs the order's remaining refundable amount.");
        }

        if (amount > remaining)
        {
            return RefundDecisionOutcome.AmountExceedsRemaining;
        }

        return approvedBy.Count + 1 >= requiredApprovals
            ? RefundDecisionOutcome.Approved
            : RefundDecisionOutcome.AwaitingSecondApproval;
    }

    /// <summary>
    /// Throws <see cref="ArgumentException"/> unless <paramref name="amount"/> can be stored for <paramref name="action"/>:
    /// null for a reject, and null (the full amount) or more than zero with at most two decimal places for an approval.
    /// </summary>
    public static void ThrowIfInvalidAmount(RefundAction action, decimal? amount, string paramName)
    {
        if (amount is not { } value)
        {
            return;
        }

        if (action != RefundAction.Approve)
        {
            throw new ArgumentException("Only an approval has an amount.", paramName);
        }

        if (value <= 0 || value != decimal.Round(value, 2))
        {
            throw new ArgumentException("An approved amount is more than zero, with at most two decimal places.", paramName);
        }
    }
}
