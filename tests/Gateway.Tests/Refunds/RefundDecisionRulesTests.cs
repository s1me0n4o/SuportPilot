using SupportPilot.Gateway.Refunds;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.Gateway.Tests.Refunds;

public class RefundDecisionRulesTests
{
    [Theory]
    [InlineData(RefundRequestStatus.Approved, RefundAction.Approve)]
    [InlineData(RefundRequestStatus.Approved, RefundAction.Reject)]
    [InlineData(RefundRequestStatus.Rejected, RefundAction.Approve)]
    [InlineData(RefundRequestStatus.Rejected, RefundAction.Reject)]
    [InlineData(RefundRequestStatus.Executed, RefundAction.Approve)]
    [InlineData(RefundRequestStatus.Executed, RefundAction.Reject)]
    [InlineData(RefundRequestStatus.Failed, RefundAction.Approve)]
    [InlineData(RefundRequestStatus.Failed, RefundAction.Reject)]
    [InlineData(RefundRequestStatus.DeadLettered, RefundAction.Approve)]
    [InlineData(RefundRequestStatus.DeadLettered, RefundAction.Reject)]
    public void NotPending_IsAlreadyDecided(RefundRequestStatus current, RefundAction action)
    {
        Assert.Equal(RefundDecisionOutcome.AlreadyDecided, Decide(current, [], 1, action, "jane"));
        Assert.Equal(RefundDecisionOutcome.AlreadyDecided, Decide(current, ["jane"], 2, action, "jane"));
    }

    [Theory]
    [InlineData(1, new string[0])]
    [InlineData(2, new string[0])]
    [InlineData(2, new[] { "jane" })]
    [InlineData(2, new[] { "john" })]
    public void Reject_OfAPendingRequest_Rejects(int required, string[] approvedBy)
    {
        // Any approver may reject, including the one who already approved.
        Assert.Equal(RefundDecisionOutcome.Rejected, Decide(RefundRequestStatus.Pending, approvedBy, required, RefundAction.Reject, "jane"));
    }

    [Fact]
    public void FirstApprove_WhenOneIsRequired_Approves()
    {
        Assert.Equal(RefundDecisionOutcome.Approved, Decide(RefundRequestStatus.Pending, [], 1, RefundAction.Approve, "jane"));
    }

    [Fact]
    public void FirstApprove_WhenTwoAreRequired_AwaitsSecondApproval()
    {
        Assert.Equal(
            RefundDecisionOutcome.AwaitingSecondApproval,
            Decide(RefundRequestStatus.Pending, [], 2, RefundAction.Approve, "jane"));
    }

    [Fact]
    public void SecondApprove_ByADifferentApprover_Approves()
    {
        Assert.Equal(RefundDecisionOutcome.Approved, Decide(RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john"));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public void SecondApprove_BySameApprover_IsSameApprover(int required)
    {
        Assert.Equal(RefundDecisionOutcome.SameApprover, Decide(RefundRequestStatus.Pending, ["jane"], required, RefundAction.Approve, "jane"));
    }

    [Fact]
    public void SameApprover_ComparesOrdinally()
    {
        // Approver names are lowercase by validation; the comparison itself is exact.
        Assert.Equal(RefundDecisionOutcome.Approved, Decide(RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "Jane"));
    }

    [Fact]
    public void ThresholdLoweredBetweenApprovals_StillCompletesWithExistingApprovals()
    {
        // A request that already has one approval needs only one more, never fewer than one.
        Assert.Equal(RefundDecisionOutcome.Approved, Decide(RefundRequestStatus.Pending, ["jane"], 1, RefundAction.Approve, "john"));
    }

    [Fact]
    public void UndefinedAction_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Decide(RefundRequestStatus.Pending, [], 1, (RefundAction)7, "jane"));
    }

    private const decimal Proposed = 450.00m;

    public static TheoryData<RefundRequestStatus, string[], int, RefundAction, string, decimal?, decimal?, RefundDecisionOutcome> Amounts() => new()
    {
        // A partial or full first approval.
        { RefundRequestStatus.Pending, [], 1, RefundAction.Approve, "jane", null, 225.00m, RefundDecisionOutcome.Approved },
        { RefundRequestStatus.Pending, [], 1, RefundAction.Approve, "jane", null, 450.00m, RefundDecisionOutcome.Approved },
        { RefundRequestStatus.Pending, [], 1, RefundAction.Approve, "jane", null, 0.01m, RefundDecisionOutcome.Approved },
        { RefundRequestStatus.Pending, [], 2, RefundAction.Approve, "jane", null, 225.00m, RefundDecisionOutcome.AwaitingSecondApproval },
        // More than the proposed amount.
        { RefundRequestStatus.Pending, [], 1, RefundAction.Approve, "jane", null, 450.01m, RefundDecisionOutcome.AmountTooHigh },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john", 225.00m, 450.01m, RefundDecisionOutcome.AmountTooHigh },
        // The second approval must approve the first approval's amount; an omitted amount is the full amount.
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john", 300.00m, 300.00m, RefundDecisionOutcome.Approved },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john", 300.00m, 250.00m, RefundDecisionOutcome.AmountDiffers },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john", 300.00m, 300.01m, RefundDecisionOutcome.AmountDiffers },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john", 300.00m, null, RefundDecisionOutcome.AmountDiffers },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john", 450.00m, null, RefundDecisionOutcome.Approved },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john", 450.00m, 450.00m, RefundDecisionOutcome.Approved },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john", 450.00m, 449.99m, RefundDecisionOutcome.AmountDiffers },
        // 300 and 300.00 are the same amount.
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john", 300m, 300.00m, RefundDecisionOutcome.Approved },
        // Precedence: already decided first, then reject, then amount too high, then same approver, then amount differs.
        { RefundRequestStatus.Approved, ["jane"], 2, RefundAction.Approve, "john", 300.00m, 999.00m, RefundDecisionOutcome.AlreadyDecided },
        { RefundRequestStatus.Rejected, [], 1, RefundAction.Approve, "jane", null, 999.00m, RefundDecisionOutcome.AlreadyDecided },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Reject, "john", 300.00m, null, RefundDecisionOutcome.Rejected },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "jane", 300.00m, 999.00m, RefundDecisionOutcome.AmountTooHigh },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "jane", 300.00m, 250.00m, RefundDecisionOutcome.SameApprover },
        { RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "jane", 300.00m, null, RefundDecisionOutcome.SameApprover },
        // A threshold lowered between approvals still needs the same amount.
        { RefundRequestStatus.Pending, ["jane"], 1, RefundAction.Approve, "john", 300.00m, null, RefundDecisionOutcome.AmountDiffers },
    };

    [Theory]
    [MemberData(nameof(Amounts))]
    public void Decide_Amounts(
        RefundRequestStatus current,
        string[] approvedBy,
        int required,
        RefundAction action,
        string approver,
        decimal? firstApprovedAmount,
        decimal? requestedAmount,
        RefundDecisionOutcome expected)
    {
        Assert.Equal(
            expected,
            RefundDecisionRules.Decide(
                current, approvedBy, required, action, approver, Proposed, firstApprovedAmount, requestedAmount, Proposed));
    }

    public static TheoryData<string[], int, decimal?, decimal?, decimal, RefundDecisionOutcome> Remaining() => new()
    {
        // Nothing refunded yet, part refunded, everything refunded.
        { [], 1, null, null, 450.00m, RefundDecisionOutcome.Approved },
        { [], 1, null, null, 225.00m, RefundDecisionOutcome.AmountExceedsRemaining },
        { [], 1, null, 225.00m, 225.00m, RefundDecisionOutcome.Approved },
        { [], 1, null, 225.01m, 225.00m, RefundDecisionOutcome.AmountExceedsRemaining },
        { [], 1, null, 0.01m, 0.00m, RefundDecisionOutcome.AmountExceedsRemaining },
        { [], 1, null, null, 0.00m, RefundDecisionOutcome.AmountExceedsRemaining },
        { [], 2, null, 225.00m, 225.00m, RefundDecisionOutcome.AwaitingSecondApproval },
        { [], 2, null, null, 225.00m, RefundDecisionOutcome.AmountExceedsRemaining },
        // The second approval is checked against what remains now, after the first approval's amount must match.
        { ["jane"], 2, 300.00m, 300.00m, 300.00m, RefundDecisionOutcome.Approved },
        { ["jane"], 2, 300.00m, 300.00m, 299.99m, RefundDecisionOutcome.AmountExceedsRemaining },
        { ["jane"], 2, 300.00m, 200.00m, 200.00m, RefundDecisionOutcome.AmountDiffers },
        // Amount too high and same approver come first.
        { [], 1, null, 450.01m, 0.00m, RefundDecisionOutcome.AmountTooHigh },
        { ["jane"], 2, 300.00m, null, 0.00m, RefundDecisionOutcome.AmountDiffers },
    };

    [Theory]
    [MemberData(nameof(Remaining))]
    public void Decide_RemainingAmount(
        string[] approvedBy, int required, decimal? firstApprovedAmount, decimal? requestedAmount, decimal remaining,
        RefundDecisionOutcome expected)
    {
        var approver = approvedBy.Length == 0 ? "jane" : "john";
        Assert.Equal(
            expected,
            RefundDecisionRules.Decide(
                RefundRequestStatus.Pending, approvedBy, required, RefundAction.Approve, approver, Proposed, firstApprovedAmount,
                requestedAmount, remaining));
    }

    [Fact]
    public void Decide_SameApproverComesBeforeTheRemainingAmount()
    {
        Assert.Equal(
            RefundDecisionOutcome.SameApprover,
            RefundDecisionRules.Decide(
                RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "jane", Proposed, Proposed, null, 0.00m));
    }

    [Fact]
    public void Decide_ApprovalWithoutRemainingAmount_Throws()
    {
        var exception = Assert.Throws<ArgumentNullException>(() => RefundDecisionRules.Decide(
            RefundRequestStatus.Pending, [], 1, RefundAction.Approve, "jane", Proposed, null, null, null));
        Assert.Equal("remainingAmount", exception.ParamName);
    }

    [Theory]
    [InlineData(RefundRequestStatus.Pending, RefundAction.Reject, RefundDecisionOutcome.Rejected)]
    [InlineData(RefundRequestStatus.Approved, RefundAction.Approve, RefundDecisionOutcome.AlreadyDecided)]
    [InlineData(RefundRequestStatus.Executed, RefundAction.Approve, RefundDecisionOutcome.AlreadyDecided)]
    public void Decide_RejectOrDecided_DoesNotNeedTheRemainingAmount(
        RefundRequestStatus current, RefundAction action, RefundDecisionOutcome expected)
    {
        Assert.Equal(expected, RefundDecisionRules.Decide(current, [], 1, action, "jane", Proposed, null, null, null));
    }

    [Theory]
    [InlineData(RefundAction.Approve, null)]
    [InlineData(RefundAction.Reject, null)]
    [InlineData(RefundAction.Approve, "225.00")]
    [InlineData(RefundAction.Approve, "0.01")]
    [InlineData(RefundAction.Approve, "225")]
    public void ThrowIfInvalidAmount_ValidAmount_DoesNotThrow(RefundAction action, string? amount)
    {
        RefundDecisionRules.ThrowIfInvalidAmount(action, Parse(amount), "command");
    }

    [Theory]
    [InlineData(RefundAction.Reject, "225.00")]
    [InlineData(RefundAction.Approve, "0")]
    [InlineData(RefundAction.Approve, "-1")]
    [InlineData(RefundAction.Approve, "225.001")]
    [InlineData(RefundAction.Approve, "0.001")]
    public void ThrowIfInvalidAmount_InvalidAmount_Throws(RefundAction action, string amount)
    {
        var exception = Assert.Throws<ArgumentException>(() => RefundDecisionRules.ThrowIfInvalidAmount(action, Parse(amount), "command"));
        Assert.Equal("command", exception.ParamName);
    }

    private static decimal? Parse(string? amount) =>
        amount is null ? null : decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);

    // The rules without an explicit amount: every approval approves the full proposed amount.
    private static RefundDecisionOutcome Decide(
        RefundRequestStatus current, IReadOnlyList<string> approvedBy, int requiredApprovals, RefundAction action, string approver) =>
        RefundDecisionRules.Decide(
            current, approvedBy, requiredApprovals, action, approver, Proposed, approvedBy.Count > 0 ? Proposed : null, null, Proposed);
}
