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

    /// <param name="httpClient">Tests pass a client with a fake handler; null uses the SDK's own.</param>
    public static IChatClient Create(ModelOptions options, HttpClient? httpClient = null)
    {
        if (string.Equals(options.Provider, AnthropicProvider, StringComparison.OrdinalIgnoreCase))
        {
            return CreateAnthropicClient(options, httpClient).AsIChatClient(options.ModelId!, options.MaxOutputTokens);
        }

        // Never echo the configured value.
        throw new InvalidOperationException($"{ModelOptions.SectionName}:{nameof(ModelOptions.Provider)} is not a supported provider.");
    }

    /// <summary>
    /// The Anthropic client with the configured retries (default none, so the ticket queue's retry and
    /// dead-letter path is the only retry) and a per-request timeout below the handler timeout.
    /// </summary>
    public static AnthropicClient CreateAnthropicClient(ModelOptions options, HttpClient? httpClient = null)
    {
        var client = new AnthropicClient
        {
            ApiKey = options.ApiKey!,
            MaxRetries = options.MaxRetries,
            Timeout = options.RequestTimeout,
        };

        return httpClient is null ? client : (AnthropicClient)client.WithOptions(clientOptions => clientOptions with { HttpClient = httpClient });
    }
}
