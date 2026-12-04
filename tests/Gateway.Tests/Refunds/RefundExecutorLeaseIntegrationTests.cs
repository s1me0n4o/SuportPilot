using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SupportPilot.Database;
using SupportPilot.Gateway.Refunds.Execution;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// Opt-in tests of <see cref="PostgresRefundExecutorLease"/> against the real PostgreSQL from infra/docker-compose.yml:
/// run with SUPPORTPILOT_INTEGRATION_TESTS=1, override the connection string with ConnectionStrings__Postgres. The
/// advisory lock is database-wide, so no Gateway with refund execution may run against the same database meanwhile. Each
/// test applies the migrations first, so the fencing token sequence exists.
/// </summary>
public class RefundExecutorLeaseIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";
    private const string DefaultPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Hold_ReturnsTheSameTokenWhileHeld()
    {
        await SkipUnlessOptedInAndMigrateAsync();
        await using var lease = new PostgresRefundExecutorLease(ConnectionString());

        var token = await lease.TryHoldAsync(Ct);

        Assert.NotNull(token);
        Assert.True(token > 0);
        // Held: later calls only check the connection and return the same token, without taking a new one.
        Assert.Equal(token, await lease.TryHoldAsync(Ct));
        Assert.Equal(token, await lease.TryHoldAsync(Ct));
    }

    [Fact]
    public async Task SecondLease_IsRefusedWhileTheFirstIsHeldAndGrantedAfterDispose()
    {
        await SkipUnlessOptedInAndMigrateAsync();
        var first = new PostgresRefundExecutorLease(ConnectionString());
        await using var second = new PostgresRefundExecutorLease(ConnectionString());

        long? firstToken;
        try
        {
            firstToken = await first.TryHoldAsync(Ct);
            Assert.NotNull(firstToken);
            // Held: later calls keep it.
            Assert.Equal(firstToken, await first.TryHoldAsync(Ct));

            Assert.Null(await second.TryHoldAsync(Ct));
            Assert.Null(await second.TryHoldAsync(Ct));
        }
        finally
        {
            await first.DisposeAsync();
        }

        var secondToken = await second.TryHoldAsync(Ct);
        Assert.NotNull(secondToken);
        Assert.True(secondToken > firstToken);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.TryHoldAsync(Ct));
    }

    [Fact]
    public async Task BrokenConnection_IsReplacedAndTheLeaseTakenAgain()
    {
        await SkipUnlessOptedInAndMigrateAsync();
        await using var adminSource = NpgsqlDataSource.Create(ConnectionString());
        await using var lease = new PostgresRefundExecutorLease(ConnectionString());
        var before = await lease.TryHoldAsync(Ct);
        Assert.NotNull(before);

        // Kill the session that holds the advisory lock: the server drops the lock with it.
        await using (var kill = adminSource.CreateCommand("""
            SELECT pg_terminate_backend(pid) FROM pg_locks
            WHERE locktype = 'advisory' AND granted AND pid <> pg_backend_pid()
              AND ((classid::bigint << 32) | objid::bigint) = $1
            """))
        {
            kill.Parameters.Add(new NpgsqlParameter<long> { TypedValue = PostgresRefundExecutorLease.AdvisoryLockKey });
            Assert.Equal(true, await kill.ExecuteScalarAsync(Ct));
        }

        // The next check finds the connection broken, opens a new one and takes the free lock again, with a newer token.
        var after = await lease.TryHoldAsync(Ct);
        Assert.NotNull(after);
        Assert.True(after > before);
        Assert.Equal(after, await lease.TryHoldAsync(Ct));
        await using var other = new PostgresRefundExecutorLease(ConnectionString());
        Assert.Null(await other.TryHoldAsync(Ct));
    }

    [Fact]
    public async Task UnlockFails_TheClosedConnectionStillReleasesTheLease()
    {
        await SkipUnlessOptedInAndMigrateAsync();
        // Pooling=true in the configured string must not matter: the lease never pools its connection.
        var unlockCalls = 0;
        var first = new PostgresRefundExecutorLease(ConnectionString() + ";Pooling=true", _ =>
        {
            unlockCalls++;
            throw new InvalidOperationException("unlock failed");
        });
        await using var second = new PostgresRefundExecutorLease(ConnectionString());

        Assert.NotNull(await first.TryHoldAsync(Ct));
        Assert.Null(await second.TryHoldAsync(Ct));

        await first.DisposeAsync();

        // The unlock failed, but the connection was closed instead of going back to a pool with the lock on its
        // session: the server released the lock, and the next instance takes it at once.
        Assert.Equal(1, unlockCalls);
        Assert.NotNull(await second.TryHoldAsync(Ct));
    }

    [Fact]
    public async Task NextvalFails_ThrowsAndReleasesTheLock()
    {
        await SkipUnlessOptedInAndMigrateAsync();
        await using var adminSource = NpgsqlDataSource.Create(ConnectionString());
        var schema = $"lease_test_{Guid.NewGuid():N}";
        await using (var create = adminSource.CreateCommand($"CREATE SCHEMA {schema}"))
        {
            await create.ExecuteNonQueryAsync(Ct);
        }

        try
        {
            // The search_path is an empty schema: the advisory lock is taken, but the sequence cannot be resolved.
            var emptySchema = new NpgsqlConnectionStringBuilder(ConnectionString()) { SearchPath = schema }.ConnectionString;
            await using var failing = new PostgresRefundExecutorLease(emptySchema);

            var exception = await Assert.ThrowsAsync<PostgresException>(() => failing.TryHoldAsync(Ct));
            Assert.Equal(PostgresErrorCodes.UndefinedTable, exception.SqlState);

            // The connection that took the lock was closed, so the lock is free at once.
            await using var other = new PostgresRefundExecutorLease(ConnectionString());
            var token = await other.TryHoldAsync(Ct);
            Assert.NotNull(token);

            // No hold or token was kept for the failed lease: it now finds the lease held elsewhere.
            Assert.Null(await failing.TryHoldAsync(Ct));
        }
        finally
        {
            await using var drop = adminSource.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        return string.IsNullOrWhiteSpace(value) ? DefaultPostgres : value;
    }

    private static async Task SkipUnlessOptedInAndMigrateAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString());
        await new PostgresMigrationRunner(dataSource, MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
            .MigrateAsync(Ct);
    }
}
