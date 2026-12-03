using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using SupportPilot.Marketplace;

namespace SupportPilot.McpServer.Tools;

/// <summary>The id rule, the party check and the error shape that the read and write tools share.</summary>
internal static partial class ToolHelpers
{
    public const int MaxIdLength = 100;

    /// <summary>1-100 characters of <c>[A-Za-z0-9._:-]</c>.</summary>
    public static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= MaxIdLength && IdPattern().IsMatch(id);

    /// <summary>True when the requester is the order's client or freelancer.</summary>
    public static bool IsParty(Order order, string requesterId) =>
        string.Equals(order.ClientId, requesterId, StringComparison.Ordinal)
        || string.Equals(order.FreelancerId, requesterId, StringComparison.Ordinal);

    /// <summary>An error result with one fixed text block.</summary>
    public static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };

    // \z rather than $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[A-Za-z0-9._:-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
