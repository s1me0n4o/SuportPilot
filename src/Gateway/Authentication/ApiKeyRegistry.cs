using System.Collections.Frozen;
using Microsoft.Extensions.Options;

namespace SupportPilot.Gateway.Authentication;

/// <summary>The configured keys, looked up by the SHA-256 of the presented key.</summary>
public sealed class ApiKeyRegistry
{
    private readonly FrozenDictionary<string, ApiKeyEntry> _keysByHash;

    public ApiKeyRegistry(IOptions<ApiKeyOptions> options)
    {
        _keysByHash = (options.Value.Keys ?? [])
            .ToFrozenDictionary(entry => entry.Sha256, StringComparer.Ordinal);
    }

    /// <summary>True when the key is configured; <paramref name="tenantId"/> is then its tenant.</summary>
    public bool TryAuthenticate(string presentedKey, out string tenantId)
    {
        if (_keysByHash.TryGetValue(ApiKeyHasher.Hash(presentedKey), out var entry))
        {
            tenantId = entry.TenantId;
            return true;
        }

        tenantId = string.Empty;
        return false;
    }
}
