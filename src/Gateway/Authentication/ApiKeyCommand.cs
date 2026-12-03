using System.Text.Json;

namespace SupportPilot.Gateway.Authentication;

/// <summary>
/// The <c>new-api-key &lt;tenant&gt; [--role &lt;role&gt;]</c> command: prints a fresh key and the
/// <c>ApiKeys:Keys</c> entry (with its hash and role) to configure, without starting the host.
/// </summary>
public static class ApiKeyCommand
{
    public const string Name = "new-api-key";
    public const string RoleOption = "--role";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// True only when the arguments are <c>["new-api-key", tenant]</c> or <c>["new-api-key", tenant, "--role", role]</c>.
    /// </summary>
    public static bool IsRequested(string[] args) => args is [Name, _] or [Name, _, RoleOption, _];

    /// <summary>
    /// Returns 0 after printing the key and its entry, or 1 for an invalid tenant, an unknown role or extra
    /// arguments (the usage goes to <paramref name="error"/>, nothing to <paramref name="output"/>).
    /// </summary>
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        var tenant = args.Length is 2 or 4 ? args[1] : null;
        var role = ApiKeyRole.Tickets;
        var argumentsValid = args switch
        {
            [Name, _] => true,
            [Name, _, RoleOption, var roleText] => ApiKeyRoleText.TryParse(roleText, out role),
            _ => false,
        };

        if (!argumentsValid || !TenantId.IsValid(tenant))
        {
            error.WriteLine(
                $"Usage: {Name} <tenant> [{RoleOption} {string.Join("|", Enum.GetNames<ApiKeyRole>())}]. " +
                $"The tenant must be a lowercase slug of 1-{TenantId.MaxLength} characters (a-z, 0-9, '-'). " +
                $"The role defaults to {nameof(ApiKeyRole.Tickets)}.");
            return 1;
        }

        var (key, sha256) = ApiKeyGenerator.Create();
        var entry = new ApiKeyEntry
        {
            Name = $"{tenant}-{DateTime.UtcNow:yyyyMMddHHmmss}",
            TenantId = tenant!,
            Sha256 = sha256,
            Role = role,
        };

        output.WriteLine(key);
        output.WriteLine(JsonSerializer.Serialize(entry, JsonOptions));
        return 0;
    }
}
