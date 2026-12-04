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
        Assert.Equal(RefundDecisionOutcome.AlreadyDecided, RefundDecisionRules.Decide(current, [], 1, action, "jane"));
        Assert.Equal(RefundDecisionOutcome.AlreadyDecided, RefundDecisionRules.Decide(current, ["jane"], 2, action, "jane"));
    }

    [Theory]
    [InlineData(1, new string[0])]
    [InlineData(2, new string[0])]
    [InlineData(2, new[] { "jane" })]
    [InlineData(2, new[] { "john" })]
    public void Reject_OfAPendingRequest_Rejects(int required, string[] approvedBy)
    {
        // Any approver may reject, including the one who already approved.
        Assert.Equal(RefundDecisionOutcome.Rejected, RefundDecisionRules.Decide(RefundRequestStatus.Pending, approvedBy, required, RefundAction.Reject, "jane"));
    }

    [Fact]
    public void FirstApprove_WhenOneIsRequired_Approves()
    {
        Assert.Equal(RefundDecisionOutcome.Approved, RefundDecisionRules.Decide(RefundRequestStatus.Pending, [], 1, RefundAction.Approve, "jane"));
    }

    [Fact]
    public void FirstApprove_WhenTwoAreRequired_AwaitsSecondApproval()
    {
        Assert.Equal(
            RefundDecisionOutcome.AwaitingSecondApproval,
            RefundDecisionRules.Decide(RefundRequestStatus.Pending, [], 2, RefundAction.Approve, "jane"));
    }

    [Fact]
    public void SecondApprove_ByADifferentApprover_Approves()
    {
        Assert.Equal(RefundDecisionOutcome.Approved, RefundDecisionRules.Decide(RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "john"));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public void SecondApprove_BySameApprover_IsSameApprover(int required)
    {
        Assert.Equal(RefundDecisionOutcome.SameApprover, RefundDecisionRules.Decide(RefundRequestStatus.Pending, ["jane"], required, RefundAction.Approve, "jane"));
    }

    [Fact]
    public void SameApprover_ComparesOrdinally()
    {
        // Approver names are lowercase by validation; the comparison itself is exact.
        Assert.Equal(RefundDecisionOutcome.Approved, RefundDecisionRules.Decide(RefundRequestStatus.Pending, ["jane"], 2, RefundAction.Approve, "Jane"));
    }

    [Fact]
    public void ThresholdLoweredBetweenApprovals_StillCompletesWithExistingApprovals()
    {
        // A request that already has one approval needs only one more, never fewer than one.
        Assert.Equal(RefundDecisionOutcome.Approved, RefundDecisionRules.Decide(RefundRequestStatus.Pending, ["jane"], 1, RefundAction.Approve, "john"));
    }

    [Fact]
    public void UndefinedAction_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RefundDecisionRules.Decide(RefundRequestStatus.Pending, [], 1, (RefundAction)7, "jane"));
    }
}
