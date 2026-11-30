namespace SupportPilot.Database;

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>Apply pending migrations when the host starts. Off by default; on in Development.</summary>
    public bool MigrateOnStartup { get; set; }

    /// <summary>The time a whole migration run may take, including waiting for the lock. Must be positive.</summary>
    public TimeSpan MigrationTimeout { get; set; } = TimeSpan.FromMinutes(1);
}
