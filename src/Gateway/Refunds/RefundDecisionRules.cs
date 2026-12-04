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
}

/// <summary>The approval rules, shared by the store and its test fake.</summary>
public static class RefundDecisionRules
{
    /// <summary>
    /// Any approver may reject a Pending request, even after an approval. An approval completes the request once it
    /// has <paramref name="requiredApprovals"/> approvals from different approvers; the same approver cannot approve twice.
    /// An undefined <paramref name="action"/> throws <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    public static RefundDecisionOutcome Decide(
        RefundRequestStatus current,
        IReadOnlyList<string> approvedBy,
        int requiredApprovals,
        RefundAction action,
        string approver)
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

        if (approvedBy.Contains(approver, StringComparer.Ordinal))
        {
            return RefundDecisionOutcome.SameApprover;
        }

        return approvedBy.Count + 1 >= requiredApprovals
            ? RefundDecisionOutcome.Approved
            : RefundDecisionOutcome.AwaitingSecondApproval;
    }
}
