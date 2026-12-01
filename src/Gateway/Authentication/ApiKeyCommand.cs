using System.Text.Json;

namespace SupportPilot.Gateway.Authentication;

/// <summary>
/// The <c>new-api-key &lt;tenant&gt;</c> command: prints a fresh key and the <c>ApiKeys:Keys</c>
/// entry (with its hash) to configure, without starting the host.
/// </summary>
public static class ApiKeyCommand
{
    public const string Name = "new-api-key";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>True only when the arguments are exactly <c>["new-api-key", tenant]</c>.</summary>
    public static bool IsRequested(string[] args) => args is [Name, _];

    /// <summary>Returns 0 after printing the key and its entry, or 1 for an invalid tenant (nothing printed to output).</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        var tenant = args.Length == 2 ? args[1] : null;
        if (!TenantId.IsValid(tenant))
        {
            error.WriteLine($"Usage: {Name} <tenant>. The tenant must be a lowercase slug of 1-{TenantId.MaxLength} characters (a-z, 0-9, '-').");
            return 1;
        }

        var (key, sha256) = ApiKeyGenerator.Create();
        var entry = new ApiKeyEntry
        {
            Name = $"{tenant}-{DateTime.UtcNow:yyyyMMddHHmmss}",
            TenantId = tenant!,
            Sha256 = sha256,
        };

        output.WriteLine(key);
        output.WriteLine(JsonSerializer.Serialize(entry, JsonOptions));
        return 0;
    }
}
