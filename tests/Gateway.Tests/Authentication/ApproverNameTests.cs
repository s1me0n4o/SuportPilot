using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

public class ApproverNameTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("jane")]
    [InlineData("jane.doe")]
    [InlineData("jane_doe-2")]
    [InlineData("jane.doe@acme.test")]
    [InlineData("0ops")]
    public void IsValid_HandleOrEmail_ReturnsTrue(string value)
    {
        Assert.True(ApproverName.IsValid(value));
    }

    [Fact]
    public void IsValid_64Chars_ReturnsTrue()
    {
        Assert.Equal(64, ApproverName.MaxLength);
        Assert.True(ApproverName.IsValid(new string('a', 64)));
    }

    [Fact]
    public void IsValid_65Chars_ReturnsFalse()
    {
        Assert.False(ApproverName.IsValid(new string('a', 65)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Jane")]
    [InlineData("JANE.DOE@ACME.TEST")]
    [InlineData("jane doe")]
    [InlineData(" jane")]
    [InlineData(".jane")]
    [InlineData("@jane")]
    [InlineData("-jane")]
    [InlineData("jane\n")]
    [InlineData("jane\0")]
    [InlineData("jane/doe")]
    [InlineData("jäne")]
    public void IsValid_Invalid_ReturnsFalse(string? value)
    {
        Assert.False(ApproverName.IsValid(value));
    }
}
