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

    [Theory]
    [InlineData(RefundRequestKind.Refund, "refund")]
    [InlineData(RefundRequestKind.Clawback, "clawback")]
    public void ParseWithRequestId_KnownValue_Parses(RefundRequestKind kind, string stored)
    {
        Assert.Equal(kind, RefundRequestKindText.Parse(stored, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("Clawback")]
    [InlineData("")]
    [InlineData(null)]
    public void ParseWithRequestId_UnknownValue_ThrowsNamingTheRequestId(string? value)
    {
        var requestId = Guid.Parse("6f1c2d3e-4b5a-4c6d-8e7f-90a1b2c3d4e5");

        var exception = Assert.Throws<FormatException>(() => RefundRequestKindText.Parse(value!, requestId));

        Assert.Equal(
            "The stored kind of refund request 6f1c2d3e-4b5a-4c6d-8e7f-90a1b2c3d4e5 is not a known RefundRequestKind.",
            exception.Message);
        Assert.IsType<FormatException>(exception.InnerException);
        if (!string.IsNullOrEmpty(value))
        {
            // The stored text is not echoed: only the id points at the row.
            Assert.DoesNotContain(value, exception.Message, StringComparison.Ordinal);
        }
    }
}
