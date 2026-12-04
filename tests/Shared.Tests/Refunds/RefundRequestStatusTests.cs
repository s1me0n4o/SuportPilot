using SupportPilot.Shared.Refunds;

namespace SupportPilot.Shared.Tests.Refunds;

public class RefundRequestStatusTests
{
    [Fact]
    public void Members_ArePendingApprovedRejectedExecutedFailedDeadLettered()
    {
        Assert.Equal(["Pending", "Approved", "Rejected", "Executed", "Failed", "DeadLettered"], Enum.GetNames<RefundRequestStatus>());
    }

    [Theory]
    [InlineData("Pending", RefundRequestStatus.Pending)]
    [InlineData("Approved", RefundRequestStatus.Approved)]
    [InlineData("Rejected", RefundRequestStatus.Rejected)]
    [InlineData("Executed", RefundRequestStatus.Executed)]
    [InlineData("Failed", RefundRequestStatus.Failed)]
    [InlineData("DeadLettered", RefundRequestStatus.DeadLettered)]
    public void Parse_ReadsStoredNames(string value, RefundRequestStatus expected)
    {
        Assert.Equal(expected, RefundRequestStatusText.Parse(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bogus")]
    [InlineData("approved")]
    [InlineData("APPROVED")]
    [InlineData("1")]
    [InlineData(" Pending")]
    [InlineData("Rejected\n")]
    public void Parse_UnknownValue_Throws(string value)
    {
        Assert.Throws<FormatException>(() => RefundRequestStatusText.Parse(value));
    }
}
