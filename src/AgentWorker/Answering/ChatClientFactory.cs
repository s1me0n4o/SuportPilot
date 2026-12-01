using Anthropic;
using Microsoft.Extensions.AI;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// Builds the <see cref="IChatClient"/> for the configured provider. Building never connects:
/// the first request does.
/// </summary>
public static class ChatClientFactory
{
    public const string AnthropicProvider = "Anthropic";

    public static bool IsSupported(string? provider) =>
        string.Equals(provider, AnthropicProvider, StringComparison.OrdinalIgnoreCase);

    public static IChatClient Create(ModelOptions options)
    {
        if (string.Equals(options.Provider, AnthropicProvider, StringComparison.OrdinalIgnoreCase))
        {
            var client = new AnthropicClient { ApiKey = options.ApiKey! };
            return client.AsIChatClient(options.ModelId!, options.MaxOutputTokens);
        }

        // Never echo the configured value.
        throw new InvalidOperationException($"{ModelOptions.SectionName}:{nameof(ModelOptions.Provider)} is not a supported provider.");
    }
}
