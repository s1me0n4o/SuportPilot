namespace SupportPilot.Database;

public interface IMigrationRunner
{
    /// <summary>Applies the pending migrations and returns the ones this call applied (empty when up to date).</summary>
    Task<IReadOnlyList<Migration>> MigrateAsync(CancellationToken cancellationToken);
}
