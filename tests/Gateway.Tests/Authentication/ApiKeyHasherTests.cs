using System.Security.Cryptography;
using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

public class ApiKeyHasherTests
{
    [Theory]
    [InlineData("abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    public void Hash_KnownVector(string key, string expected)
    {
        Assert.Equal(expected, ApiKeyHasher.Hash(key));
    }

    [Fact]
    public void Hash_UsesUtf8Bytes()
    {
        var expected = Convert.ToHexStringLower(SHA256.HashData([0xC3, 0xA9]));

        Assert.Equal(expected, ApiKeyHasher.Hash("\u00e9"));
    }
}
