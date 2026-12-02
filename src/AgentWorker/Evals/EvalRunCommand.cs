using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Retrieval;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Evals;

/// <summary>The parsed <c>eval-run</c> options.</summary>
public sealed record EvalRunArguments(string CasesDir, string OutFile);

/// <summary>
/// The <c>eval-run --cases &lt;dir&gt; --out &lt;file&gt;</c> command: runs every golden ticket case through the real
/// agent loop (the configured model, one McpServer process per case and the RAG service) and writes one transcript
/// line per case for <c>python -m evals.report</c>, without starting the host. It makes real, billed model calls.
/// Exit codes: 0 when every case has a record (run errors included), 1 when the run was cancelled or the output could
/// not be written, 2 for a usage error, invalid configuration or invalid cases. Messages name options, keys and files,
/// never configuration values.
/// </summary>
public static class EvalRunCommand
{
    public const string Name = "eval-run";
    public const string CasesOption = "--cases";
    public const string OutOption = "--out";

    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitUsage = 2;

    public const string Usage = $"Usage: {Name} {CasesOption} <dir> {OutOption} <file>";

    private const string LoggerCategory = "SupportPilot.AgentWorker.Evals.EvalRunCommand";

    /// <summary>True when the first argument is <c>eval-run</c>.</summary>
    public static bool IsRequested(string[] args) => args is [Name, ..];

    /// <summary>
    /// Requires <c>--cases &lt;dir&gt;</c> and <c>--out &lt;file&gt;</c> once each, and rejects anything else. The
    /// error never echoes an argument, which could be a misplaced secret.
    /// </summary>
    public static bool TryParse(string[] args, out EvalRunArguments parsed, out string error)
    {
        parsed = new EvalRunArguments(string.Empty, string.Empty);
        error = string.Empty;
        if (!IsRequested(args))
        {
            error = Usage;
            return false;
        }

        string? cases = null;
        string? output = null;
        for (var index = 1; index < args.Length; index += 2)
        {
            var option = args[index];
            if (option is not (CasesOption or OutOption))
            {
                error = $"{Usage}. Argument {index + 1} is not a known option.";
                return false;
            }

            if ((option == CasesOption ? cases : output) is not null)
            {
                error = $"{Usage}. {option} is given more than once.";
                return false;
            }

            var value = index + 1 < args.Length ? args[index + 1] : null;
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
            {
                error = $"{Usage}. {option} needs a value.";
                return false;
            }

            if (option == CasesOption)
            {
                cases = value;
            }
            else
            {
                output = value;
            }
        }

        if (cases is null || output is null)
        {
            error = $"{Usage}. {(cases is null ? CasesOption : OutOption)} is required.";
            return false;
        }

        parsed = new EvalRunArguments(cases, output);
        return true;
    }

    public static async Task<int> RunAsync(
        IServiceProvider services, string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        if (!TryParse(args, out var arguments, out var usageError))
        {
            await stderr.WriteLineAsync(usageError);
            return ExitUsage;
        }

        // The host is never started, so ValidateOnStart does not run: reading each Value is what validates.
        TicketConsumerOptions consumer;
        IAgentRunner agentRunner;
        try
        {
            var failures = new List<string>();
            consumer = Read<TicketConsumerOptions>(services, failures)!;
            Read<ModelOptions>(services, failures);
            Read<AgentOptions>(services, failures);
            Read<McpServerLaunchOptions>(services, failures);
            Read<RetrievalOptions>(services, failures);
            if (failures.Count > 0)
            {
                await stderr.WriteLineAsync("Invalid configuration:");
                foreach (var failure in failures.Distinct(StringComparer.Ordinal))
                {
                    await stderr.WriteLineAsync("  " + failure);
                }

                return ExitUsage;
            }

            agentRunner = services.GetRequiredService<IAgentRunner>();
        }
        catch (InvalidOperationException exception)
        {
            // A binder error can quote the configured value, so only the type is printed.
            await stderr.WriteLineAsync($"Invalid configuration: a setting could not be read ({exception.GetType().Name}).");
            return ExitUsage;
        }

        IReadOnlyList<EvalCase> cases;
        try
        {
            cases = EvalCaseLoader.Load(arguments.CasesDir);
        }
        catch (EvalCaseException exception)
        {
            await stderr.WriteLineAsync($"Invalid cases: {exception.Message}");
            return ExitUsage;
        }

        var logger = services.GetService<ILoggerFactory>()?.CreateLogger<EvalRunner>() ?? NullLogger<EvalRunner>.Instance;
        var runner = new EvalRunner(agentRunner, services.GetService<TimeProvider>() ?? TimeProvider.System, consumer.HandlerTimeout, logger);

        string outPath;
        StreamWriter writer;
        try
        {
            outPath = Path.GetFullPath(arguments.OutFile);
            if (Path.GetDirectoryName(outPath) is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
            }

            writer = new StreamWriter(
                new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read), TranscriptWriter.FileEncoding);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await stderr.WriteLineAsync($"Cannot write the output file ({exception.GetType().Name}).");
            return ExitFailed;
        }

        await using (writer)
        {
            try
            {
                var summary = await runner.RunAsync(cases, writer, cancellationToken);
                await stderr.WriteLineAsync(
                    $"{Name}: {summary.Cases} cases, {summary.Answered} answered, {summary.HandedOff} handed off, {summary.Errors} errors.");
                await stdout.WriteLineAsync(outPath);
                return ExitOk;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await stderr.WriteLineAsync($"{Name}: cancelled; the records already written are kept in {outPath}.");
                return ExitFailed;
            }
            catch (IOException exception)
            {
                await stderr.WriteLineAsync($"Cannot write the output file ({exception.GetType().Name}).");
                return ExitFailed;
            }
        }
    }

    private static T? Read<T>(IServiceProvider services, List<string> failures)
        where T : class
    {
        try
        {
            return services.GetRequiredService<IOptions<T>>().Value;
        }
        catch (OptionsValidationException exception)
        {
            failures.AddRange(exception.Failures);
            return null;
        }
    }
}
