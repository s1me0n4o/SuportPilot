using System.Text.Json;
using System.Text.RegularExpressions;
using SupportPilot.AgentWorker.Guardrails;
using SupportPilot.Shared.Refunds;

namespace SupportPilot.AgentWorker.Refunds;

/// <summary>
/// Parses the camelCase JSON of the McpServer's <c>RefundProposalView</c> (<c>status</c>, <c>kind</c>, <c>orderId</c>,
/// <c>paymentIds</c>, <c>amount</c>, <c>currency</c>, <c>reason</c>; <c>message</c> is ignored). <c>kind</c> must be
/// exactly <c>refund</c> or <c>clawback</c>. The rules copy the
/// McpServer's rules, without referencing it, so a proposal that is not exactly what the McpServer returns is never
/// stored. The reason is screened again, because it is the exact text that gets stored.
/// </summary>
public static partial class RefundProposalParser
{
    public const string PendingApprovalStatus = "PendingApproval";
    public const int MaxPaymentIds = 100;
    public const int MaxReasonLength = 500;

    // numeric(12,2): at most 10 digits before the decimal point.
    private const decimal AmountLimit = 10_000_000_000m;

    /// <summary>
    /// True and the proposal when <paramref name="toolText"/> is a valid proposal; false, without throwing, otherwise.
    /// Exceptions from <paramref name="screen"/> are not caught, so the screen fails closed.
    /// </summary>
    public static bool TryParse(string toolText, IPromptInjectionScreen screen, out RefundProposal? proposal)
    {
        ArgumentNullException.ThrowIfNull(screen);
        proposal = null;
        if (string.IsNullOrEmpty(toolText))
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(toolText);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetString(root, "status", out var status)
                || !string.Equals(status, PendingApprovalStatus, StringComparison.Ordinal)
                || !TryGetKind(root, out var kind)
                || !TryGetString(root, "orderId", out var orderId)
                || !IsValidId(orderId)
                || !TryGetPaymentIds(root, out var paymentIds)
                || !TryGetAmount(root, out var amount)
                || !TryGetString(root, "currency", out var currency)
                || !CurrencyPattern().IsMatch(currency)
                || !TryGetString(root, "reason", out var reason)
                || !IsValidReason(reason)
                || screen.Screen(reason).Flagged)
            {
                return false;
            }

            proposal = new RefundProposal(orderId, paymentIds, amount, currency, reason, kind);
            return true;
        }
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString()!;
        return true;
    }

    private static bool TryGetKind(JsonElement root, out RefundRequestKind kind)
    {
        kind = default;
        if (!TryGetString(root, "kind", out var value))
        {
            return false;
        }

        switch (value)
        {
            case RefundRequestKindText.Refund:
                kind = RefundRequestKind.Refund;
                return true;
            case RefundRequestKindText.Clawback:
                kind = RefundRequestKind.Clawback;
                return true;
            default:
                return false;
        }
    }

    private static bool TryGetPaymentIds(JsonElement root, out IReadOnlyList<string> paymentIds)
    {
        paymentIds = [];
        if (!root.TryGetProperty("paymentIds", out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var count = element.GetArrayLength();
        if (count is 0 or > MaxPaymentIds)
        {
            return false;
        }

        var ids = new List<string>(count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var id = item.GetString()!;
            if (!IsValidId(id) || !seen.Add(id))
            {
                return false;
            }

            ids.Add(id);
        }

        paymentIds = ids;
        return true;
    }

    private static bool TryGetAmount(JsonElement root, out decimal amount)
    {
        amount = 0;
        return root.TryGetProperty("amount", out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetDecimal(out amount)
            && amount > 0
            && amount < AmountLimit
            && decimal.Round(amount, 2) == amount;
    }

    private static bool IsValidId(string id) => IdPattern().IsMatch(id);

    /// <summary>Not blank, at most 500 characters, and no control character other than a line feed.</summary>
    private static bool IsValidReason(string reason) =>
        !string.IsNullOrWhiteSpace(reason)
        && reason.Length <= MaxReasonLength
        && !reason.Any(character => char.IsControl(character) && character != '\n');

    [GeneratedRegex(@"^[A-Za-z0-9._:-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[A-Z]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPattern();
}
