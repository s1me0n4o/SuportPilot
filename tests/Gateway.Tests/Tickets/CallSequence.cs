namespace SupportPilot.Gateway.Tests.Tickets;

/// <summary>
/// A global, monotonically increasing counter so tests can assert the order of calls across fakes.
/// </summary>
internal static class CallSequence
{
    private static long _value;

    public static long Next() => Interlocked.Increment(ref _value);
}
