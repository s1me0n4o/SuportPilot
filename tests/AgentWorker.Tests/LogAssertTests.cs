using Xunit.Sdk;

namespace SupportPilot.AgentWorker.Tests;

public sealed class LogAssertTests
{
    [Theory]
    [InlineData("Refund request 01a250da-f59f-7ba3-ada9-1d8a00000000 approved.")] // UUID v7 that broke the old check
    [InlineData("Refund request 0450ab12-0000-7000-8000-000000000000 approved.")]
    [InlineData("Key 9f2504501c0d4e8a8f0a3b7c2d1e0f45 used.")]
    [InlineData("Amount 2500 is a different number.")]
    public void DigitsInsideIdsOrLongerNumbers_AreIgnored(string text)
    {
        LogAssert.DoesNotContainNumber("250", text);
        LogAssert.DoesNotContainNumber("450", text);
    }

    [Theory]
    [InlineData("approved 250.00 USD")]
    [InlineData("amount=250")]
    [InlineData("amount 250")]
    [InlineData("250")]
    [InlineData("total: 250,00")]
    [InlineData("(250)")]
    public void TheNumberOnItsOwn_Fails(string text)
    {
        Assert.Throws<FalseException>(() => LogAssert.DoesNotContainNumber("250", text));
    }

    [Fact]
    public void DecimalForm_FailsWhenPresent()
    {
        Assert.Throws<FalseException>(() => LogAssert.DoesNotContainNumber("450.00", "refunded 450.00 USD"));
        LogAssert.DoesNotContainNumber("450.00", "request 01a450.00ff");
    }
}
