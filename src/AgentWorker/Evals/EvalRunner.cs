using SupportPilot.AgentWorker.Answering;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Evals;

/// <summary>The outcome counts of one eval run.</summary>
public sealed record EvalRunSummary(int Cases, int Answered, int HandedOff, int Errors);

/// <summary>
/// Runs eval cases through the agent one at a time and writes one transcript line per case as it finishes. Each case
/// gets the per-case timeout; a timeout or an exception is recorded on the case's line (the exception's type name
/// only, never its message) and the run moves on. Cancelling the run's token stops it; the lines already written stay.
/// Logs carry the case id and outcome only, never ticket text, answers, tool arguments or queries.
/// </summary>
public sealed partial class EvalRunner
{
    public const string TimeoutError = "timeout";
    public const string ExceptionErrorPrefix = "exception: ";

    private const string OutcomeAnswered = "answered";

    private readonly IAgentRunner _runner;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _caseTimeout;
    private readonly ILogger<EvalRunner> _logger;

    public EvalRunner(IAgentRunner runner, TimeProvider timeProvider, TimeSpan caseTimeout, ILogger<EvalRunner> logger)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(caseTimeout, TimeSpan.Zero);
        _runner = runner;
        _timeProvider = timeProvider;
        _caseTimeout = caseTimeout;
        _logger = logger;
    }

    /// <summary>Throws <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task<EvalRunSummary> RunAsync(IReadOnlyList<EvalCase> cases, TextWriter output, CancellationToken cancellationToken)
    {
        int answered = 0, handedOff = 0, errors = 0;
        foreach (var evalCase in cases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ticket = new TicketSubmitted(
                Guid.NewGuid(), evalCase.TenantId, evalCase.RequesterId, evalCase.Subject, evalCase.Body, _timeProvider.GetUtcNow());

            AgentRunResult? result = null;
            string? error = null;
            using (var caseCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                caseCancellation.CancelAfter(_caseTimeout);
                try
                {
                    result = await _runner.RunAsync(ticket, caseCancellation.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    LogStopped(_logger, evalCase.Id);
                    throw;
                }
                catch (OperationCanceledException) when (caseCancellation.IsCancellationRequested)
                {
                    error = TimeoutError;
                }
                catch (Exception exception)
                {
                    error = ExceptionErrorPrefix + exception.GetType().Name;
                }
            }

            string outcome;
            if (error is not null)
            {
                errors++;
                outcome = error;
            }
            else if (result!.HandOffReason is { } reason)
            {
                handedOff++;
                outcome = reason;
            }
            else
            {
                answered++;
                outcome = OutcomeAnswered;
            }

            await output.WriteAsync(TranscriptWriter.Serialize(evalCase.Id, result, error) + "\n");
            await output.FlushAsync(CancellationToken.None);
            LogCase(_logger, evalCase.Id, outcome);
        }

        return new EvalRunSummary(cases.Count, answered, handedOff, errors);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval case {CaseId}: outcome {Outcome}")]
    private static partial void LogCase(ILogger logger, string caseId, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Eval run cancelled during case {CaseId}")]
    private static partial void LogStopped(ILogger logger, string caseId);
}
