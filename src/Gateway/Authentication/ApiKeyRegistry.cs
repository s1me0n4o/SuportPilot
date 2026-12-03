using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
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

    /// <summary>
    /// True when the key is configured; <paramref name="entry"/> is then its entry (tenant, role and name).
    /// </summary>
    public bool TryAuthenticate(string presentedKey, [NotNullWhen(true)] out ApiKeyEntry? entry) =>
        _keysByHash.TryGetValue(ApiKeyHasher.Hash(presentedKey), out entry);
}
