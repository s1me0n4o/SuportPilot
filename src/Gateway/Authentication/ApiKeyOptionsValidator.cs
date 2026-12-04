using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SupportPilot.Gateway.Authentication;

/// <summary>
/// Rejects key entries with an empty or duplicate name, an invalid tenant, an undefined role, or a hash
/// that is not 64 lowercase hex characters or is used twice. A <see cref="ApiKeyRole.RefundApprover"/> entry needs a
/// valid <see cref="ApiKeyEntry.Approver"/> that no other approver entry of its tenant uses (one key per human
/// approver); a <see cref="ApiKeyRole.Tickets"/> entry must not have one. Messages name the entry, never its hash.
/// </summary>
public sealed partial class ApiKeyOptionsValidator : IValidateOptions<ApiKeyOptions>
{
    public ValidateOptionsResult Validate(string? name, ApiKeyOptions options)
    {
        var failures = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        var approvers = new HashSet<(string TenantId, string Approver)>();

        var keys = options.Keys ?? [];
        for (var i = 0; i < keys.Count; i++)
        {
            var entry = keys[i];
            if (entry is null)
            {
                failures.Add($"{Label(i, null)}: the entry is empty.");
                continue;
            }

            var label = Label(i, entry.Name);
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                failures.Add($"{label}: Name is required.");
            }
            else if (!names.Add(entry.Name))
            {
                failures.Add($"{label}: Name is used by another key.");
            }

            if (!TenantId.IsValid(entry.TenantId))
            {
                failures.Add($"{label}: TenantId must be a lowercase slug of 1-{TenantId.MaxLength} characters (a-z, 0-9, '-').");
            }

            if (!Enum.IsDefined(entry.Role))
            {
                failures.Add($"{label}: Role must be one of {string.Join(", ", Enum.GetNames<ApiKeyRole>())}.");
            }

            if (entry.Role == ApiKeyRole.RefundApprover)
            {
                if (!ApproverName.IsValid(entry.Approver))
                {
                    failures.Add(
                        $"{label}: Approver is required for a {nameof(ApiKeyRole.RefundApprover)} key and must be a lowercase " +
                        $"handle or email address of 1-{ApproverName.MaxLength} characters (a-z, 0-9, '.', '_', '@', '-').");
                }
                else if (!approvers.Add((entry.TenantId ?? string.Empty, entry.Approver!)))
                {
                    failures.Add($"{label}: Approver is used by another {nameof(ApiKeyRole.RefundApprover)} key of the same tenant (one key per human approver).");
                }
            }
            else if (entry.Approver is not null)
            {
                failures.Add($"{label}: Approver is only allowed on a {nameof(ApiKeyRole.RefundApprover)} key.");
            }

            if (entry.Sha256 is null || !Sha256Pattern().IsMatch(entry.Sha256))
            {
                failures.Add($"{label}: Sha256 must be exactly 64 lowercase hex characters.");
            }
            else if (!hashes.Add(entry.Sha256))
            {
                failures.Add($"{label}: Sha256 is used by another key.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string Label(int index, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? $"{ApiKeyOptions.SectionName}:Keys:{index}"
            : $"{ApiKeyOptions.SectionName}:Keys:{index} ('{name}')";

    [GeneratedRegex(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();
}
