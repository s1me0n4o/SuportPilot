using System.Text.Json;

namespace SupportPilot.Gateway.Authentication;

/// <summary>
/// The <c>new-api-key &lt;tenant&gt; [--role &lt;role&gt; [--approver &lt;name&gt;]]</c> command: prints a fresh key and
/// the <c>ApiKeys:Keys</c> entry (with its hash, role and approver) to configure, without starting the host.
/// </summary>
public static class ApiKeyCommand
{
    public const string Name = "new-api-key";
    public const string RoleOption = "--role";
    public const string ApproverOption = "--approver";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// True only when the arguments are <c>["new-api-key", tenant]</c>, <c>["new-api-key", tenant, "--role", role]</c>
    /// or <c>["new-api-key", tenant, "--role", role, "--approver", name]</c>.
    /// </summary>
    public static bool IsRequested(string[] args) =>
        args is [Name, _] or [Name, _, RoleOption, _] or [Name, _, RoleOption, _, ApproverOption, _];

    /// <summary>
    /// Returns 0 after printing the key and its entry, or 1 for an invalid tenant, an unknown role, a
    /// <see cref="ApiKeyRole.RefundApprover"/> key without a valid <c>--approver</c>, an <c>--approver</c> on a
    /// <see cref="ApiKeyRole.Tickets"/> key or extra arguments (the usage goes to <paramref name="error"/>, nothing to
    /// <paramref name="output"/>).
    /// </summary>
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        // IsRequested allows only the three shapes: tenant at [1], role at [3], approver at [5].
        var argumentsValid = IsRequested(args);
        var tenant = argumentsValid ? args[1] : null;
        var role = ApiKeyRole.Tickets;
        if (argumentsValid && args.Length >= 4)
        {
            argumentsValid = ApiKeyRoleText.TryParse(args[3], out role);
        }

        var approver = argumentsValid && args.Length == 6 ? args[5] : null;

        // A RefundApprover key names exactly one valid approver; a Tickets key has none.
        var approverValid = role == ApiKeyRole.RefundApprover ? ApproverName.IsValid(approver) : approver is null;

        if (!argumentsValid || !approverValid || !TenantId.IsValid(tenant))
        {
            error.WriteLine(
                $"Usage: {Name} <tenant> [{RoleOption} {string.Join("|", Enum.GetNames<ApiKeyRole>())}] [{ApproverOption} <name>]. " +
                $"The tenant must be a lowercase slug of 1-{TenantId.MaxLength} characters (a-z, 0-9, '-'). " +
                $"The role defaults to {nameof(ApiKeyRole.Tickets)}. " +
                $"{ApproverOption} is required with {nameof(ApiKeyRole.RefundApprover)} and not allowed with {nameof(ApiKeyRole.Tickets)}: " +
                $"the one person who holds the key, a lowercase handle or email address of 1-{ApproverName.MaxLength} characters " +
                "(a-z, 0-9, '.', '_', '@', '-').");
            return 1;
        }

        var (key, sha256) = ApiKeyGenerator.Create();
        var entry = new ApiKeyEntry
        {
            Name = $"{tenant}-{DateTime.UtcNow:yyyyMMddHHmmss}",
            TenantId = tenant!,
            Sha256 = sha256,
            Role = role,
            Approver = approver,
        };

        output.WriteLine(key);
        output.WriteLine(JsonSerializer.Serialize(entry, JsonOptions));
        return 0;
    }
}
