using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

public class ApiKeyGeneratorTests
{
    [Fact]
    public void Create_Returns46CharKeyWithPrefix()
    {
        var (key, _) = ApiKeyGenerator.Create();

        Assert.Equal(46, key.Length);
        Assert.StartsWith("sp_", key, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_UsesOnlyBase64UrlCharactersAfterPrefix()
    {
        var (key, _) = ApiKeyGenerator.Create();

        Assert.Matches("^[A-Za-z0-9_-]{43}$", key["sp_".Length..]);
    }

    [Fact]
    public void Create_ReturnsHashOfKey()
    {
        var (key, sha256) = ApiKeyGenerator.Create();

        Assert.Equal(ApiKeyHasher.Hash(key), sha256);
        Assert.Matches("^[0-9a-f]{64}$", sha256);
    }

    [Fact]
    public void Create_TwoCalls_ReturnDifferentKeys()
    {
        var first = ApiKeyGenerator.Create();
        var second = ApiKeyGenerator.Create();

        Assert.NotEqual(first.Key, second.Key);
        Assert.NotEqual(first.Sha256, second.Sha256);
    }
}
