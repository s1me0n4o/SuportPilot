namespace SupportPilot.AgentWorker.Answering;

/// <summary>
/// The model returned an empty or whitespace answer. Counts as a failed attempt, so the ticket is retried.
/// </summary>
public sealed class EmptyModelAnswerException : Exception
{
    public EmptyModelAnswerException()
        : base("The model returned an empty answer.")
    {
    }
}
