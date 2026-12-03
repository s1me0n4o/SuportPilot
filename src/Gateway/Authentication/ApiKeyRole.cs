using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;

namespace SupportPilot.Gateway.Authentication;

/// <summary>
/// What an API key may do. Each key has exactly one role, so a ticket-submitting key cannot decide refunds and an
/// approver key cannot submit tickets.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiKeyRole>))]
[TypeConverter(typeof(ApiKeyRoleConverter))]
public enum ApiKeyRole
{
    /// <summary>Submits and reads tickets (<c>/tickets</c>). The default.</summary>
    Tickets,

    /// <summary>Lists and decides the tenant's refund requests (<c>/refund-requests</c>).</summary>
    RefundApprover,
}

public static class ApiKeyRoleText
{
    /// <summary>Accepts only an exact member name: no numbers, no other casing, no combinations.</summary>
    public static bool TryParse(string? value, out ApiKeyRole role)
    {
        foreach (var candidate in Enum.GetValues<ApiKeyRole>())
        {
            if (string.Equals(candidate.ToString(), value, StringComparison.Ordinal))
            {
                role = candidate;
                return true;
            }
        }

        role = default;
        return false;
    }
}

/// <summary>
/// Binds <see cref="ApiKeyRole"/> from configuration with <see cref="ApiKeyRoleText.TryParse"/>. Anything else (a
/// number, a misspelt role, a comma-separated list) binds to <see cref="Unknown"/>, which is not a defined role, so
/// <see cref="ApiKeyOptionsValidator"/> rejects it and the Gateway refuses to start. Throwing here would not work:
/// the configuration binder silently drops a list element that fails to bind, so the key would just vanish.
/// </summary>
public sealed class ApiKeyRoleConverter() : EnumConverter(typeof(ApiKeyRole))
{
    public const ApiKeyRole Unknown = (ApiKeyRole)(-1);

    public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value) =>
        value is string text
            ? ApiKeyRoleText.TryParse(text, out var role) ? role : Unknown
            : base.ConvertFrom(context, culture, value);
}
