using SupportPilot.Shared.Refunds;

namespace SupportPilot.Shared.Tests.Refunds;

public class RefundRequestKindTextTests
{
    [Fact]
    public void Members_AreRefundAndClawback()
    {
        Assert.Equal(["Refund", "Clawback"], Enum.GetNames<RefundRequestKind>());
    }

    [Theory]
    [InlineData(RefundRequestKind.Refund, "refund")]
    [InlineData(RefundRequestKind.Clawback, "clawback")]
    public void ToStoredAndParse_RoundTrip(RefundRequestKind kind, string stored)
    {
        Assert.Equal(stored, RefundRequestKindText.ToStored(kind));
        Assert.Equal(kind, RefundRequestKindText.Parse(stored));
        Assert.Equal(kind, RefundRequestKindText.Parse(RefundRequestKindText.ToStored(kind)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void ToStored_UndefinedKind_Throws(int kind)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundRequestKindText.ToStored((RefundRequestKind)kind));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Refund")]
    [InlineData("Clawback")]
    [InlineData("CLAWBACK")]
    [InlineData("partial")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData(" refund")]
    [InlineData("clawback\n")]
    public void Parse_UnknownValue_Throws(string value)
    {
        Assert.Throws<FormatException>(() => RefundRequestKindText.Parse(value));
    }

    [Fact]
    public void Parse_Null_Throws()
    {
        Assert.Throws<FormatException>(() => RefundRequestKindText.Parse(null!));
    }
}
