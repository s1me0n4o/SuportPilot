using System.Security.Cryptography;
using System.Text;

namespace SupportPilot.Gateway.Authentication;

public static class ApiKeyHasher
{
    /// <summary>
    /// The lowercase hex SHA-256 of the key's UTF-8 bytes (64 characters). A plain hash is enough:
    /// generated keys carry 256 bits of entropy, so there is nothing to brute-force.
    /// </summary>
    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
