using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace SupportPilot.Database;

/// <summary>
/// Applies pending migrations to PostgreSQL in one transaction, under a transaction-scoped advisory
/// lock, and records each one in the <c>schema_migrations</c> journal. Concurrent runners (for
/// example the Gateway and the AgentWorker starting together) serialize on the lock: one applies,
/// the others wait and then find nothing to do. Any failure rolls back the whole run.
/// Tables are unqualified, so they follow the connection's <c>search_path</c>.
/// </summary>
public sealed class PostgresMigrationRunner : IMigrationRunner
{
    /// <summary>
    /// The advisory lock key every SupportPilot service uses for migrations: the ASCII bytes of
    /// "SuppPilt" (0x5375_7070_5069_6C74). Do not change it, or old and new builds stop excluding each other.
    /// </summary>
    public const long AdvisoryLockKey = 0x5375_7070_5069_6C74;

    public const string JournalTable = "schema_migrations";

    private const string LockSql = "SELECT pg_advisory_xact_lock($1)";

    private const string CreateJournalSql = $"""
        CREATE TABLE IF NOT EXISTS {JournalTable} (
            version    integer     PRIMARY KEY,
            name       text        NOT NULL,
            applied_at timestamptz NOT NULL DEFAULT now()
        )
        """;

    private const string AppliedVersionsSql = $"SELECT version FROM {JournalTable}";

    private const string JournalInsertSql = $"INSERT INTO {JournalTable} (version, name) VALUES ($1, $2)";

    private readonly NpgsqlDataSource _dataSource;
    private readonly IReadOnlyList<Migration> _migrations;
    private readonly ILogger<PostgresMigrationRunner> _logger;

    public PostgresMigrationRunner(
        NpgsqlDataSource dataSource,
        IReadOnlyList<Migration> migrations,
        ILogger<PostgresMigrationRunner> logger)
    {
        _dataSource = dataSource;
        _migrations = migrations.OrderBy(migration => migration.Version).ToArray();
        _logger = logger;
    }

    public async Task<IReadOnlyList<Migration>> MigrateAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockCommand = new NpgsqlCommand(LockSql, connection, transaction))
        {
            lockCommand.Parameters.Add(new NpgsqlParameter<long> { TypedValue = AdvisoryLockKey, NpgsqlDbType = NpgsqlDbType.Bigint });
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var createJournal = new NpgsqlCommand(CreateJournalSql, connection, transaction))
        {
            await createJournal.ExecuteNonQueryAsync(cancellationToken);
        }

        var appliedVersions = new HashSet<int>();
        await using (var readApplied = new NpgsqlCommand(AppliedVersionsSql, connection, transaction))
        await using (var reader = await readApplied.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                appliedVersions.Add(reader.GetInt32(0));
            }
        }

        var applied = new List<Migration>();
        foreach (var migration in _migrations.Where(migration => !appliedVersions.Contains(migration.Version)))
        {
            await using (var apply = new NpgsqlCommand(migration.Sql, connection, transaction))
            {
                await apply.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var journal = new NpgsqlCommand(JournalInsertSql, connection, transaction))
            {
                journal.Parameters.Add(new NpgsqlParameter<int> { TypedValue = migration.Version, NpgsqlDbType = NpgsqlDbType.Integer });
                journal.Parameters.Add(new NpgsqlParameter<string> { TypedValue = migration.Name, NpgsqlDbType = NpgsqlDbType.Text });
                await journal.ExecuteNonQueryAsync(cancellationToken);
            }

            applied.Add(migration);
        }

        await transaction.CommitAsync(cancellationToken);

        if (applied.Count == 0)
        {
            _logger.LogInformation("Database schema is up to date.");
        }

        foreach (var migration in applied)
        {
            _logger.LogInformation("Applied migration {Version:D4} {Name}.", migration.Version, migration.Name);
        }

        return applied;
    }
}
