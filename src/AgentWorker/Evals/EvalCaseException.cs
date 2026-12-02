namespace SupportPilot.AgentWorker.Evals;

/// <summary>An invalid or missing case folder, file or line. The message names the file, line and field, never the line's content.</summary>
public sealed class EvalCaseException(string message) : Exception(message);
