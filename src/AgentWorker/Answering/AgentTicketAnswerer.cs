using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.AgentWorker.Guardrails;
using SupportPilot.AgentWorker.Refunds;
using SupportPilot.AgentWorker.Retrieval;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// Answers a ticket with an agent loop. The stored ticket's subject and body are screened for prompt injection first:
/// a flagged ticket hands off before any McpServer process starts or any model call is made. Then the model may call the allowlisted McpServer read tools and the worker-side
/// <c>search_policies</c> tool, then answers from their results. One tool session (one McpServer process) is started
/// per call, with the ticket's stored tenant and requester, before the first model call. Policy searches always use
/// the stored ticket's tenant; only chunks that pass the similarity gate reach the model, and a failed or
/// unconfident search ends the loop. Every <c>[Pn]</c> citation in the answer must be a chunk returned for this
/// ticket, and a <c>Sources:</c> list is appended. The arguments of every tool call the model requests are screened
/// before the call runs; a flagged call is not run, nor is any later call of its batch, and the ticket hands off.
/// Exceptions from the screen are not caught, so it fails closed. An <c>issue_refund</c> call runs like any other McpServer
/// tool call; when it returns a proposal that <see cref="RefundProposalParser"/> accepts, the run ends at once with the
/// fixed <see cref="RefundPendingAnswer"/> and the proposal (later calls of its batch are not run), so the model never
/// writes that answer. An ok result the parser rejects hands off; an error result goes back to the model. Step, tool-call and token limits, a failed or unconfident search
/// an invalid citation and a flagged ticket or tool call end with <see cref="HandOffAnswer"/>, which is returned rather than thrown so the ticket is
/// not retried at the same cost. Model and session-start exceptions are not caught: they reach the delivery handler,
/// which retries or dead-letters the message. Logs never contain the ticket text, the answer, tool arguments, search
/// queries or tool results. <see cref="RunAsync"/> also returns what the loop did (tool calls, cited chunks and the
/// hand-off reason) for the eval harness; <see cref="AnswerAsync"/> returns only its answer and refund proposal.
/// </summary>
public sealed partial class AgentTicketAnswerer : ITicketAnswerer, IAgentRunner
{
    public const string HandOffAnswer =
        "Thanks for your patience. We could not resolve this automatically, so a human support agent will follow up on your ticket.";

    public const string RefundPendingAnswer =
        "Thanks for your patience. We have asked a human support agent to approve a refund for your order. No money has moved yet: the refund is issued only after a human approves it.";

    public const string ToolCallLimitText = "Not run: the tool-call limit for this ticket was reached.";

    // The hand-off outcomes: logged, and returned as AgentRunResult.HandOffReason.
    public const string OutcomeSteps = "limit_steps";
    public const string OutcomeToolCalls = "limit_tool_calls";
    public const string OutcomeTokens = "limit_tokens";
    public const string OutcomeSearchFailed = "policy_search_failed";
    public const string OutcomeNoConfidentPolicy = "no_confident_policy";
    public const string OutcomeInvalidCitation = "invalid_citation";
    public const string OutcomePromptInjectionTicket = "prompt_injection_ticket";
    public const string OutcomePromptInjectionToolCall = "prompt_injection_tool_call";
    public const string OutcomeRefundProposalInvalid = "refund_proposal_invalid";

    private const string OutcomeAnswered = "answered";
    private const string OutcomeRefundProposed = "refund_proposed";
    private const string SearchOutcomeOk = "ok";
    private const string StageTicket = "ticket";
    private const string StageToolCall = "tool_call";

    private readonly IChatClient _chatClient;
    private readonly IToolSessionFactory _sessionFactory;
    private readonly IPolicySearchClient _policySearch;
    private readonly IPromptInjectionScreen _screen;
    private readonly ModelOptions _model;
    private readonly AgentOptions _agent;
    private readonly RetrievalOptions _retrieval;
    private readonly ILogger<AgentTicketAnswerer> _logger;

    public AgentTicketAnswerer(
        IChatClient chatClient,
        IToolSessionFactory sessionFactory,
        IPolicySearchClient policySearch,
        IPromptInjectionScreen screen,
        IOptions<ModelOptions> modelOptions,
        IOptions<AgentOptions> agentOptions,
        IOptions<RetrievalOptions> retrievalOptions,
        ILogger<AgentTicketAnswerer> logger)
    {
        _chatClient = chatClient;
        _sessionFactory = sessionFactory;
        _policySearch = policySearch;
        _screen = screen;
        _model = modelOptions.Value;
        _agent = agentOptions.Value;
        _retrieval = retrievalOptions.Value;
        _logger = logger;
    }

    public async Task<TicketAnswer> AnswerAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
    {
        var run = await RunAsync(ticket, cancellationToken);
        return new TicketAnswer(run.Answer, run.RefundProposal);
    }

    public async Task<AgentRunResult> RunAsync(TicketSubmitted ticket, CancellationToken cancellationToken)
    {
        var ticketVerdict = PromptInjectionGuard.ScreenTicket(_screen, ticket.Subject, ticket.Body);
        if (ticketVerdict.Flagged)
        {
            LogInjectionFlagged(_logger, ticket.TicketId, ticket.TenantId, StageTicket, ticketVerdict.RuleId!);
            return HandOff(ticket, new LoopUsage(), [], OutcomePromptInjectionTicket);
        }

        await using var session = await _sessionFactory.StartAsync(
            new AgentTicketContext(ticket.TenantId, ticket.RequesterId), cancellationToken);

        List<ChatMessage> history =
        [
            new(ChatRole.System, TicketPrompt.SystemPrompt),
            new(ChatRole.User, TicketPrompt.BuildUserMessage(ticket)),
        ];
        var usage = new LoopUsage();
        var policies = new PolicySearchTool();
        var requested = new List<AgentToolCall>();
        List<AITool> tools = [.. session.Tools, PolicySearchTool.Declaration];

        for (var step = 1; step <= _agent.MaxSteps; step++)
        {
            if (usage.ChargedTokens >= _agent.MaxTokensPerTicket)
            {
                return HandOff(ticket, usage, requested, OutcomeTokens);
            }

            var offerTools = step < _agent.MaxSteps && usage.ToolCalls < _agent.MaxToolCalls;
            var options = new ChatOptions
            {
                ModelId = _model.ModelId,
                MaxOutputTokens = _model.MaxOutputTokens,
                Tools = offerTools ? [.. tools] : null,
                // No tool choice without tools: the model must answer in text.
                ToolMode = offerTools ? ChatToolMode.Auto : null,
            };

            var response = await _chatClient.GetResponseAsync(history, options, cancellationToken);
            usage.Steps = step;
            usage.Add(response.Usage, _model.MaxOutputTokens);

            var calls = response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().ToList();
            requested.AddRange(calls.Select(call => new AgentToolCall(
                call.Name, call.Arguments is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(call.Arguments))));
            if (calls.Count == 0)
            {
                var answer = response.Text?.Trim();
                if (string.IsNullOrEmpty(answer))
                {
                    throw new EmptyModelAnswerException();
                }

                if (!TryAppendSources(answer, policies, out var cited, out var citations))
                {
                    return HandOff(ticket, usage, requested, OutcomeInvalidCitation);
                }

                LogFinished(_logger, ticket.TicketId, ticket.TenantId, usage.Steps, usage.ToolCalls, usage.InputTokens, usage.OutputTokens, OutcomeAnswered);
                return new AgentRunResult(cited, requested, citations, HandOffReason: null);
            }

            if (!offerTools)
            {
                return HandOff(ticket, usage, requested, step == _agent.MaxSteps ? OutcomeSteps : OutcomeToolCalls);
            }

            if (usage.ChargedTokens >= _agent.MaxTokensPerTicket)
            {
                return HandOff(ticket, usage, requested, OutcomeTokens);
            }

            history.AddRange(response.Messages);
            var results = new List<AIContent>(calls.Count);
            foreach (var call in calls)
            {
                if (usage.ToolCalls >= _agent.MaxToolCalls)
                {
                    var limited = new ToolCallOutcome(true, ToolCallLimitText);
                    LogToolCall(_logger, ticket.TicketId, ToolResultFormatter.SafeName(call.Name), "error");
                    results.Add(new FunctionResultContent(call.CallId, ToolResultFormatter.Wrap(call.Name, limited)));
                    continue;
                }

                var callVerdict = PromptInjectionGuard.ScreenToolArguments(_screen, call.Arguments);
                if (callVerdict.Flagged)
                {
                    LogInjectionToolCallFlagged(
                        _logger, ticket.TicketId, ticket.TenantId, StageToolCall, ToolResultFormatter.SafeName(call.Name), callVerdict.RuleId!);
                    return HandOff(ticket, usage, requested, OutcomePromptInjectionToolCall);
                }

                usage.ToolCalls++;
                if (string.Equals(call.Name, AgentTools.SearchPolicies, StringComparison.Ordinal))
                {
                    var search = await SearchPoliciesAsync(ticket, call, policies, cancellationToken);
                    if (search.HandOffOutcome is { } handOffOutcome)
                    {
                        return HandOff(ticket, usage, requested, handOffOutcome);
                    }

                    LogToolCall(_logger, ticket.TicketId, AgentTools.SearchPolicies, search.IsError ? "error" : "ok");
                    results.Add(new FunctionResultContent(call.CallId, search.Result));
                    continue;
                }

                var outcome = await session.CallAsync(call.Name, call.Arguments, cancellationToken);
                LogToolCall(_logger, ticket.TicketId, ToolResultFormatter.SafeName(call.Name), outcome.IsError ? "error" : "ok");
                if (!outcome.IsError && string.Equals(call.Name, AgentTools.IssueRefund, StringComparison.Ordinal))
                {
                    if (!RefundProposalParser.TryParse(outcome.Text, _screen, out var proposal))
                    {
                        return HandOff(ticket, usage, requested, OutcomeRefundProposalInvalid);
                    }

                    // The run ends here: no further model call, and the rest of the batch is not run.
                    LogFinished(_logger, ticket.TicketId, ticket.TenantId, usage.Steps, usage.ToolCalls, usage.InputTokens, usage.OutputTokens, OutcomeRefundProposed);
                    return new AgentRunResult(RefundPendingAnswer, requested, [], HandOffReason: null, RefundProposal: proposal);
                }

                results.Add(new FunctionResultContent(call.CallId, ToolResultFormatter.Wrap(call.Name, outcome)));
            }

            history.Add(new ChatMessage(ChatRole.Tool, results));
        }

        return HandOff(ticket, usage, requested, OutcomeSteps);
    }

    /// <summary>
    /// Runs one <c>search_policies</c> call for the stored ticket's tenant. An invalid query is an error result
    /// without a search; a failed search or one without a confident chunk ends the loop.
    /// </summary>
    private async Task<SearchCallResult> SearchPoliciesAsync(
        TicketSubmitted ticket, FunctionCallContent call, PolicySearchTool policies, CancellationToken cancellationToken)
    {
        if (!PolicySearchTool.TryReadQuery(call.Arguments, out var query))
        {
            var invalid = ToolResultFormatter.Wrap(AgentTools.SearchPolicies, new ToolCallOutcome(true, PolicySearchTool.InvalidQueryText));
            return new SearchCallResult(invalid, IsError: true, HandOffOutcome: null);
        }

        var result = await _policySearch.SearchAsync(ticket.TenantId, query, cancellationToken);
        if (!result.Succeeded)
        {
            LogSearch(_logger, ticket.TicketId, 0, 0, OutcomeSearchFailed);
            return new SearchCallResult(string.Empty, IsError: true, OutcomeSearchFailed);
        }

        // The gate reads only the cosine similarity, never the RRF score.
        var kept = result.Chunks
            .Where(chunk => chunk.Similarity is { } similarity && similarity >= _retrieval.MinSimilarity)
            .ToList();
        if (kept.Count == 0)
        {
            LogSearch(_logger, ticket.TicketId, result.Chunks.Count, 0, OutcomeNoConfidentPolicy);
            return new SearchCallResult(string.Empty, IsError: true, OutcomeNoConfidentPolicy);
        }

        LogSearch(_logger, ticket.TicketId, result.Chunks.Count, kept.Count, SearchOutcomeOk);
        return new SearchCallResult(PolicySearchTool.Format(policies.Register(kept)), IsError: false, HandOffOutcome: null);
    }

    /// <summary>
    /// Checks every <c>[Pn]</c> marker against the chunks returned for this ticket and appends a <c>Sources:</c> list
    /// of the cited ids, in id order, and returns the cited chunks in the same order. False when a marker names an id
    /// that was never returned. An answer without markers is returned unchanged, with no cited chunks.
    /// </summary>
    private static bool TryAppendSources(
        string answer, PolicySearchTool policies, out string cited, out IReadOnlyList<PolicyChunk> citations)
    {
        cited = answer;
        citations = [];
        var ids = new SortedDictionary<int, RegisteredPolicy>();
        foreach (Match match in CitationPattern().Matches(answer))
        {
            if (!policies.TryGet(match.Groups["id"].Value, out var policy))
            {
                return false;
            }

            ids[int.Parse(policy.Id.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture)] = policy;
        }

        if (ids.Count == 0)
        {
            return true;
        }

        var text = new StringBuilder(answer).Append("\n\nSources:");
        foreach (var policy in ids.Values)
        {
            text.Append("\n[").Append(policy.Id).Append("] ")
                .Append(PolicySearchTool.OneLine(policy.Chunk.Title)).Append(", ")
                .Append(PolicySearchTool.OneLine(policy.Chunk.Section)).Append(" (")
                .Append(PolicySearchTool.OneLine(policy.Chunk.SourcePath)).Append(')');
        }

        cited = text.ToString();
        citations = ids.Values.Select(policy => policy.Chunk).ToList();
        return true;
    }

    private sealed record SearchCallResult(string Result, bool IsError, string? HandOffOutcome);

    private AgentRunResult HandOff(TicketSubmitted ticket, LoopUsage usage, List<AgentToolCall> requested, string outcome)
    {
        LogLimitReached(_logger, ticket.TicketId, ticket.TenantId, usage.Steps, usage.ToolCalls, usage.InputTokens, usage.OutputTokens, outcome);
        return new AgentRunResult(HandOffAnswer, requested, [], outcome);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ticket {TicketId} for tenant {TenantId}: prompt-injection screen flagged the {Stage} (rule {RuleId})")]
    private static partial void LogInjectionFlagged(ILogger logger, Guid ticketId, string tenantId, string stage, string ruleId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ticket {TicketId} for tenant {TenantId}: prompt-injection screen flagged the {Stage} {ToolName} (rule {RuleId})")]
    private static partial void LogInjectionToolCallFlagged(ILogger logger, Guid ticketId, string tenantId, string stage, string toolName, string ruleId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId}: tool {ToolName} returned {ToolOutcome}")]
    private static partial void LogToolCall(ILogger logger, Guid ticketId, string toolName, string toolOutcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ticket {TicketId}: policy search returned {ResultCount} results, kept {KeptCount}, outcome {SearchOutcome}")]
    private static partial void LogSearch(ILogger logger, Guid ticketId, int resultCount, int keptCount, string searchOutcome);

    [GeneratedRegex(@"\[(?<id>P[0-9]+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationPattern();
}
