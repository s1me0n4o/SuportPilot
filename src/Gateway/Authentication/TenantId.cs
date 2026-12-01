using System.Text.RegularExpressions;

namespace SupportPilot.Gateway.Authentication;

/// <summary>The tenant slug rule: lowercase a-z, 0-9 and '-', starting with a letter or digit, 1-63 characters.</summary>
public static partial class TenantId
{
    public const int MaxLength = 63;

    public static bool IsValid(string? value) => value is not null && Pattern().IsMatch(value);

    // \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
