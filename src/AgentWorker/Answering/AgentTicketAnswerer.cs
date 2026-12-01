using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// Answers a ticket with an agent loop: the model may call the allowlisted McpServer read tools, then answers from
/// their results. One tool session (one McpServer process) is started per call, with the ticket's stored tenant and
/// requester, before the first model call. Step, tool-call and token limits end the loop with
/// <see cref="HandOffAnswer"/>, which is returned rather than thrown so the ticket is not retried at the same cost.
/// Model and session-start exceptions are not caught: they reach the delivery handler, which retries or
/// dead-letters the message. Logs never contain the ticket text, the answer, tool arguments or tool results.
/// </summary>
public sealed partial class AgentTicketAnswerer : ITicketAnswerer
{
    public const string HandOffAnswer =
        "Thanks for your patience. We could not resolve this automatically, so a human support agent will follow up on your ticket.";

    public const string ToolCallLimitText = "Not run: the tool-call limit for this ticket was reached.";

    private const string OutcomeAnswered = "answered";
    private const string OutcomeSteps = "limit_steps";
    private const string OutcomeToolCalls = "limit_tool_calls";
    private const string OutcomeTokens = "limit_tokens";

    private readonly IChatClient _chatClient;
    private readonly IToolSessionFactory _sessionFactory;
    private readonly ModelOptions _model;
    private readonly AgentOptions _agent;
    private readonly ILogger<AgentTicketAnswerer> _logger;

    public AgentTicketAnswerer(
        IChatClient chatClient,
        IToolSessionFactory sessionFactory,
        IOptions<ModelOptions> modelOptions,
        IOptions<AgentOptions> agentOptions,
        ILogger<AgentTicketAnswerer> logger)
    {
        _chatClient = chatClient;
        _sessionFactory = sessionFactory;
        _model = modelOptions.Value;
        _agent = agentOptions.Value;
        _logger = logger;
    }

    public async Task<string> AnswerAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
    {
        await using var session = await _sessionFactory.StartAsync(
            new AgentTicketContext(ticket.TenantId, ticket.RequesterId), cancellationToken);

        List<ChatMessage> history =
        [
            new(ChatRole.System, TicketPrompt.SystemPrompt),
            new(ChatRole.User, TicketPrompt.BuildUserMessage(ticket)),
        ];
        var usage = new LoopUsage();

        for (var step = 1; step <= _agent.MaxSteps; step++)
        {
            if (usage.ChargedTokens >= _agent.MaxTokensPerTicket)
            {
                return HandOff(ticket, usage, OutcomeTokens);
            }

            var offerTools = step < _agent.MaxSteps && usage.ToolCalls < _agent.MaxToolCalls && session.Tools.Count > 0;
            var options = new ChatOptions
            {
                ModelId = _model.ModelId,
                MaxOutputTokens = _model.MaxOutputTokens,
                Tools = offerTools ? [.. session.Tools] : null,
                // No tool choice without tools: the model must answer in text.
                ToolMode = offerTools ? ChatToolMode.Auto : null,
            };

            var response = await _chatClient.GetResponseAsync(history, options, cancellationToken);
            usage.Steps = step;
            usage.Add(response.Usage, _model.MaxOutputTokens);

            var calls = response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
            {
                var answer = response.Text?.Trim();
                if (string.IsNullOrEmpty(answer))
                {
                    throw new EmptyModelAnswerException();
                }

                LogFinished(_logger, ticket.TicketId, ticket.TenantId, usage.Steps, usage.ToolCalls, usage.InputTokens, usage.OutputTokens, OutcomeAnswered);
                return answer;
            }

            if (!offerTools)
            {
                return HandOff(ticket, usage, step == _agent.MaxSteps ? OutcomeSteps : OutcomeToolCalls);
            }

            if (usage.ChargedTokens >= _agent.MaxTokensPerTicket)
            {
                return HandOff(ticket, usage, OutcomeTokens);
            }

            history.AddRange(response.Messages);
            var results = new List<AIContent>(calls.Count);
            foreach (var call in calls)
            {
                ToolCallOutcome outcome;
                if (usage.ToolCalls < _agent.MaxToolCalls)
                {
                    usage.ToolCalls++;
                    outcome = await session.CallAsync(call.Name, call.Arguments, cancellationToken);
                }
                else
                {
                    outcome = new ToolCallOutcome(true, ToolCallLimitText);
                }

                LogToolCall(_logger, ticket.TicketId, ToolResultFormatter.SafeName(call.Name), outcome.IsError ? "error" : "ok");
                results.Add(new FunctionResultContent(call.CallId, ToolResultFormatter.Wrap(call.Name, outcome)));
            }

            history.Add(new ChatMessage(ChatRole.Tool, results));
        }

        return HandOff(ticket, usage, OutcomeSteps);
    }

    private string HandOff(TicketSubmitted ticket, LoopUsage usage, string outcome)
    {
        LogLimitReached(_logger, ticket.TicketId, ticket.TenantId, usage.Steps, usage.ToolCalls, usage.InputTokens, usage.OutputTokens, outcome);
        return HandOffAnswer;
    }

    private sealed class LoopUsage
    {
        public int Steps { get; set; }

        public int ToolCalls { get; set; }

        public long InputTokens { get; private set; }

        public long OutputTokens { get; private set; }

        /// <summary>The tokens counted against the budget.</summary>
        public long ChargedTokens { get; private set; }

        /// <summary>
        /// Adds a response's usage. A response without usage or with a missing count is charged at least
        /// <paramref name="maxOutputTokens"/>, so the budget cannot be bypassed silently.
        /// </summary>
        public void Add(UsageDetails? usage, int maxOutputTokens)
        {
            var input = usage?.InputTokenCount;
            var output = usage?.OutputTokenCount;
            var reported = (input ?? 0) + (output ?? 0);
            InputTokens += input ?? 0;
            OutputTokens += output ?? 0;
            ChargedTokens += input is null || output is null ? Math.Max(maxOutputTokens, reported) : reported;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId} for tenant {TenantId}: {Steps} steps, {ToolCalls} tool calls, {InputTokens} input and {OutputTokens} output tokens, outcome {Outcome}")]
    private static partial void LogFinished(ILogger logger, Guid ticketId, string tenantId, int steps, int toolCalls, long inputTokens, long outputTokens, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ticket {TicketId} for tenant {TenantId}: {Steps} steps, {ToolCalls} tool calls, {InputTokens} input and {OutputTokens} output tokens, outcome {Outcome}; handing off to a human")]
    private static partial void LogLimitReached(ILogger logger, Guid ticketId, string tenantId, int steps, int toolCalls, long inputTokens, long outputTokens, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId}: tool {ToolName} returned {ToolOutcome}")]
    private static partial void LogToolCall(ILogger logger, Guid ticketId, string toolName, string toolOutcome);
}
