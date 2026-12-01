using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

public class TenantIdTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("acme")]
    [InlineData("acme-corp")]
    [InlineData("0shop-1")]
    public void IsValid_Slug_ReturnsTrue(string value)
    {
        Assert.True(TenantId.IsValid(value));
    }

    [Fact]
    public void IsValid_63Chars_ReturnsTrue()
    {
        Assert.Equal(63, TenantId.MaxLength);
        Assert.True(TenantId.IsValid(new string('a', 63)));
    }

    [Fact]
    public void IsValid_64Chars_ReturnsFalse()
    {
        Assert.False(TenantId.IsValid(new string('a', 64)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ACME")]
    [InlineData("acme corp")]
    [InlineData("../x")]
    [InlineData("-acme")]
    [InlineData("acme,acme")]
    [InlineData("acme\n")]
    [InlineData("acme_corp")]
    [InlineData("acme\0")]
    public void IsValid_Invalid_ReturnsFalse(string? value)
    {
        Assert.False(TenantId.IsValid(value));
    }
}
