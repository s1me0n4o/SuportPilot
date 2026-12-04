using Npgsql;
using SupportPilot.Gateway.Refunds.Execution;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// Opt-in tests of <see cref="PostgresRefundExecutorLease"/> against the real PostgreSQL from infra/docker-compose.yml:
/// run with SUPPORTPILOT_INTEGRATION_TESTS=1, override the connection string with ConnectionStrings__Postgres. The
/// advisory lock is database-wide, so no Gateway with refund execution may run against the same database meanwhile.
/// </summary>
public class RefundExecutorLeaseIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";
    private const string DefaultPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SecondLease_IsRefusedWhileTheFirstIsHeldAndGrantedAfterDispose()
    {
        SkipUnlessOptedIn();
        await using var firstSource = NpgsqlDataSource.Create(ConnectionString());
        await using var secondSource = NpgsqlDataSource.Create(ConnectionString());
        var first = new PostgresRefundExecutorLease(firstSource);
        await using var second = new PostgresRefundExecutorLease(secondSource);

        try
        {
            Assert.True(await first.TryHoldAsync(Ct));
            // Held: later calls keep it.
            Assert.True(await first.TryHoldAsync(Ct));

            Assert.False(await second.TryHoldAsync(Ct));
            Assert.False(await second.TryHoldAsync(Ct));
        }
        finally
        {
            await first.DisposeAsync();
        }

        Assert.True(await second.TryHoldAsync(Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.TryHoldAsync(Ct));
    }

    [Fact]
    public async Task BrokenConnection_IsReplacedAndTheLeaseTakenAgain()
    {
        SkipUnlessOptedIn();
        await using var leaseSource = NpgsqlDataSource.Create(ConnectionString());
        await using var adminSource = NpgsqlDataSource.Create(ConnectionString());
        await using var lease = new PostgresRefundExecutorLease(leaseSource);
        Assert.True(await lease.TryHoldAsync(Ct));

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

        // The next check finds the connection broken, opens a new one and takes the free lock again.
        Assert.True(await lease.TryHoldAsync(Ct));
        await using var other = new PostgresRefundExecutorLease(adminSource);
        Assert.False(await other.TryHoldAsync(Ct));
    }

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        return string.IsNullOrWhiteSpace(value) ? DefaultPostgres : value;
    }

    private static void SkipUnlessOptedIn() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);
}
