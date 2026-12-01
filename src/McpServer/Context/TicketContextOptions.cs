using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SupportPilot.McpServer.Context;

/// <summary>The <c>Ticket</c> configuration section: the ticket context the launching process passes in.</summary>
public sealed class TicketContextOptions
{
    public const string SectionName = "Ticket";

    public string? TenantId { get; set; }

    public string? RequesterId { get; set; }
}

/// <summary>
/// Validates <see cref="TicketContextOptions"/>. The tenant id follows the Gateway's tenant slug rule and the
/// requester id the Gateway's requesterId rule. Error messages name the key but never echo its value.
/// </summary>
public sealed partial class TicketContextOptionsValidator : IValidateOptions<TicketContextOptions>
{
    public const int MaxRequesterIdLength = 100;
    public const string TenantIdKey = TicketContextOptions.SectionName + ":TenantId";
    public const string RequesterIdKey = TicketContextOptions.SectionName + ":RequesterId";

    public ValidateOptionsResult Validate(string? name, TicketContextOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        if (string.IsNullOrEmpty(options.TenantId))
        {
            failures.Add($"{TenantIdKey} is required.");
        }
        else if (!TenantIdPattern().IsMatch(options.TenantId))
        {
            failures.Add($"{TenantIdKey} must be 1-63 characters of lowercase a-z, 0-9 and '-', starting with a letter or digit.");
        }

        if (string.IsNullOrEmpty(options.RequesterId))
        {
            failures.Add($"{RequesterIdKey} is required.");
        }
        else if (options.RequesterId.Length > MaxRequesterIdLength)
        {
            failures.Add($"{RequesterIdKey} must be at most {MaxRequesterIdLength} characters.");
        }
        else if (!RequesterIdPattern().IsMatch(options.RequesterId))
        {
            failures.Add($"{RequesterIdKey} may contain only letters, digits and . _ @ : -");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    // The same rules as Gateway/Authentication/TenantId and Gateway/Tickets/TicketValidator, copied so that
    // the McpServer does not depend on the Gateway. \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TenantIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._@:-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RequesterIdPattern();
}
