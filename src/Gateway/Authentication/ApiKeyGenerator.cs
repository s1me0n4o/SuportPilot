using System.Buffers.Text;
using System.Security.Cryptography;

namespace SupportPilot.Gateway.Authentication;

public static class ApiKeyGenerator
{
    public const string Prefix = "sp_";
    public const int RandomBytes = 32;

    /// <summary>A new key (<c>sp_</c> + 32 random bytes, base64url without padding) and its SHA-256.</summary>
    public static (string Key, string Sha256) Create()
    {
        var key = Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RandomBytes));
        return (key, ApiKeyHasher.Hash(key));
    }
}
