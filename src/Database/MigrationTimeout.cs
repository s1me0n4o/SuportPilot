namespace SupportPilot.Database;

internal static class MigrationTimeout
{
    public const string SettingName = DatabaseOptions.SectionName + ":" + nameof(DatabaseOptions.MigrationTimeout);

    /// <summary>
    /// Runs the migrations within <paramref name="timeout"/>. A timeout becomes a
    /// <see cref="TimeoutException"/> naming the setting; caller cancellation stays an
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<IReadOnlyList<Migration>> RunAsync(
        IMigrationRunner runner,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        try
        {
            return await runner.MigrateAsync(linked.Token);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Database migrations did not finish within {SettingName} ({timeout}).");
        }
    }
}
