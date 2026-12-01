using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// Answers a ticket with exactly one chat call. Client exceptions are not caught: they reach the
/// delivery handler, which retries or dead-letters the message.
/// </summary>
public sealed class ChatTicketAnswerer : ITicketAnswerer
{
    private readonly IChatClient _chatClient;
    private readonly ModelOptions _options;

    public ChatTicketAnswerer(IChatClient chatClient, IOptions<ModelOptions> options)
    {
        _chatClient = chatClient;
        _options = options.Value;
    }

    public async Task<string> AnswerAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
    {
        ChatMessage[] messages =
        [
            new(ChatRole.System, TicketPrompt.SystemPrompt),
            new(ChatRole.User, TicketPrompt.BuildUserMessage(ticket)),
        ];
        var chatOptions = new ChatOptions
        {
            ModelId = _options.ModelId,
            MaxOutputTokens = _options.MaxOutputTokens,
        };

        var response = await _chatClient.GetResponseAsync(messages, chatOptions, cancellationToken);

        var answer = response.Text?.Trim();
        if (string.IsNullOrEmpty(answer))
        {
            throw new EmptyModelAnswerException();
        }

        return answer;
    }
}
