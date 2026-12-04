using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SupportPilot.Gateway.Refunds.Execution;

namespace SupportPilot.Gateway.Tests.Refunds.Execution;

/// <summary>
/// Unit tests of <see cref="PostgresRefundExecutorLease"/> that need no database. Holding, losing and releasing the lock
/// against a real PostgreSQL are in the opt-in <c>RefundExecutorLeaseIntegrationTests</c>.
/// </summary>
public class PostgresRefundExecutorLeaseTests
{
    private const string Postgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("")]
    [InlineData(";Pooling=true")]
    [InlineData(";Pooling=false")]
    [InlineData(";Pooling=true;Maximum Pool Size=5")]
    public void UnpooledConnectionString_TurnsPoolingOffAndKeepsTheRest(string suffix)
    {
        var unpooled = new NpgsqlConnectionStringBuilder(PostgresRefundExecutorLease.UnpooledConnectionString(Postgres + suffix));

        Assert.False(unpooled.Pooling);
        Assert.Equal("localhost", unpooled.Host);
        Assert.Equal(5432, unpooled.Port);
        Assert.Equal("supportpilot", unpooled.Database);
        Assert.Equal("supportpilot", unpooled.Username);
        Assert.Equal("supportpilot", unpooled.Password);
    }

    [Theory]
    [InlineData("")]
    [InlineData(";Pooling=true")]
    [InlineData(";Pooling=true;Maximum Pool Size=5")]
    public async Task Lease_DataSourceIsUnpooledWhateverTheConnectionString(string suffix)
    {
        // The data source is created but never opened: no database is needed.
        await using var lease = new PostgresRefundExecutorLease(Postgres + suffix);

        AssertUnpooled(lease.DataSourceSettings);
    }

    [Fact]
    public async Task AddRefundExecution_PooledConnectionString_LeaseDataSourceIsUnpooled()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = Postgres + ";Pooling=true" })
            .Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
        services.AddRefundExecution(configuration);
        await using var provider = services.BuildServiceProvider();

        var lease = Assert.IsType<PostgresRefundExecutorLease>(provider.GetRequiredService<IRefundExecutorLease>());
        AssertUnpooled(lease.DataSourceSettings);
    }

    [Fact]
    public async Task Dispose_NothingHeld_NeverUnlocksAndLaterHoldsThrow()
    {
        var unlockCalls = 0;
        var lease = new PostgresRefundExecutorLease(Postgres, _ =>
        {
            unlockCalls++;
            return Task.CompletedTask;
        });

        await lease.DisposeAsync();
        await lease.DisposeAsync();

        Assert.Equal(0, unlockCalls);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => lease.TryHoldAsync(Ct));
    }

    [Fact]
    public async Task AddRefundExecution_LeaseUsesThePostgresConnectionStringWithoutConnecting()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = Postgres })
            .Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
        services.AddRefundExecution(configuration);
        await using var provider = services.BuildServiceProvider();

        Assert.IsType<PostgresRefundExecutorLease>(provider.GetRequiredService<IRefundExecutorLease>());
    }

    [Fact]
    public async Task AddRefundExecution_NoPostgresConnectionString_LeaseFailsNamingOnlyTheKey()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
        services.AddRefundExecution(configuration);
        await using var provider = services.BuildServiceProvider();

        var exception = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IRefundExecutorLease>());
        Assert.Contains("ConnectionStrings:Postgres", exception.Message, StringComparison.Ordinal);
    }

    private static void AssertUnpooled(NpgsqlConnectionStringBuilder settings)
    {
        Assert.False(settings.Pooling);
        Assert.Equal("localhost", settings.Host);
        Assert.Equal(5432, settings.Port);
        Assert.Equal("supportpilot", settings.Database);
        Assert.Equal("supportpilot", settings.Username);
    }
}
