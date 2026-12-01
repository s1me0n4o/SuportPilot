using Microsoft.Extensions.Options;
using SupportPilot.Gateway.Authentication;

namespace SupportPilot.Gateway.Tests.Authentication;

public class ApiKeyRegistryTests
{
    private const string FirstKey = "sp_registry-test-first";
    private const string SecondKey = "sp_registry-test-second";
    private const string OtherKey = "sp_registry-test-other";

    [Fact]
    public void KnownKey_ReturnsItsTenant()
    {
        var registry = CreateRegistry(Entry("acme-main", "acme", FirstKey), Entry("other-main", "other-tenant", OtherKey));

        Assert.True(registry.TryAuthenticate(FirstKey, out var acme));
        Assert.Equal("acme", acme);
        Assert.True(registry.TryAuthenticate(OtherKey, out var other));
        Assert.Equal("other-tenant", other);
    }

    [Fact]
    public void TwoKeysForOneTenant_BothAuthenticate()
    {
        var registry = CreateRegistry(Entry("acme-old", "acme", FirstKey), Entry("acme-new", "acme", SecondKey));

        Assert.True(registry.TryAuthenticate(FirstKey, out var first));
        Assert.True(registry.TryAuthenticate(SecondKey, out var second));
        Assert.Equal("acme", first);
        Assert.Equal("acme", second);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sp_registry-test-firsT")]
    [InlineData("sp_registry-test-first ")]
    [InlineData("unknown")]
    public void UnknownKey_DoesNotAuthenticate(string presented)
    {
        var registry = CreateRegistry(Entry("acme-main", "acme", FirstKey));

        Assert.False(registry.TryAuthenticate(presented, out var tenantId));
        Assert.Equal(string.Empty, tenantId);
    }

    [Fact]
    public void PresentedHash_DoesNotAuthenticate()
    {
        var registry = CreateRegistry(Entry("acme-main", "acme", FirstKey));

        Assert.False(registry.TryAuthenticate(ApiKeyHasher.Hash(FirstKey), out _));
    }

    [Fact]
    public void NoKeys_NothingAuthenticates()
    {
        var registry = CreateRegistry();

        Assert.False(registry.TryAuthenticate(FirstKey, out _));
    }

    private static ApiKeyRegistry CreateRegistry(params ApiKeyEntry[] entries) =>
        new(Options.Create(new ApiKeyOptions { Keys = [.. entries] }));

    private static ApiKeyEntry Entry(string name, string tenantId, string key) =>
        new() { Name = name, TenantId = tenantId, Sha256 = ApiKeyHasher.Hash(key) };
}
