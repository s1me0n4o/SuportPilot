using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SupportPilot.Database.Tests;

public class MigrateOnStartupServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Enabled_RunsOnceBeforeOtherHostedServicesStart()
    {
        var events = new List<string>();
        var runner = new FakeMigrationRunner(events);
        // The recorder is registered first, so only the lifecycle (not registration order) puts migrate first.
        using var host = BuildHost(migrateOnStartup: true, runner, events);

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);

        Assert.Equal(1, runner.Calls);
        Assert.Equal(["migrate", "start"], events);
    }

    [Fact]
    public async Task Disabled_NeverCallsRunner()
    {
        var events = new List<string>();
        var runner = new FakeMigrationRunner(events);
        using var host = BuildHost(migrateOnStartup: false, runner, events);

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);

        Assert.Equal(0, runner.Calls);
        Assert.Equal(["start"], events);
    }

    [Fact]
    public async Task RunnerThrows_HostStartFails()
    {
        var events = new List<string>();
        var failure = new InvalidOperationException("migration failed");
        var runner = new FakeMigrationRunner(events) { ExceptionToThrow = failure };
        using var host = BuildHost(migrateOnStartup: true, runner, events);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(Ct));

        Assert.Same(failure, exception);
        Assert.DoesNotContain("start", events);
    }

    [Fact]
    public async Task RunnerHangs_HostStartFailsWithTimeout()
    {
        var events = new List<string>();
        var runner = new FakeMigrationRunner(events) { HangUntilCancelled = true };
        using var host = BuildHost(migrateOnStartup: true, runner, events, TimeSpan.FromMilliseconds(100));

        var stopwatch = Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => host.StartAsync(Ct));
        stopwatch.Stop();

        Assert.Contains("Database:MigrationTimeout", exception.Message);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Took {stopwatch.Elapsed}.");
        Assert.True(runner.ObservedCancellation);
        Assert.DoesNotContain("start", events);
    }

    [Fact]
    public async Task HostTokenCancelled_StopsWithCancellationNotTimeout()
    {
        var runner = new FakeMigrationRunner { HangUntilCancelled = true };
        var service = new MigrateOnStartupService(
            runner,
            Options.Create(new DatabaseOptions { MigrateOnStartup = true, MigrationTimeout = TimeSpan.FromMinutes(1) }));
        using var hostToken = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        hostToken.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.StartingAsync(hostToken.Token));

        Assert.True(runner.ObservedCancellation);
    }

    [Fact]
    public async Task OtherLifecycleMethods_DoNothing()
    {
        var runner = new FakeMigrationRunner();
        var service = new MigrateOnStartupService(runner, Options.Create(new DatabaseOptions { MigrateOnStartup = true }));

        await service.StartAsync(Ct);
        await service.StartedAsync(Ct);
        await service.StoppingAsync(Ct);
        await service.StopAsync(Ct);
        await service.StoppedAsync(Ct);

        Assert.Equal(0, runner.Calls);
    }

    private static IHost BuildHost(bool migrateOnStartup, FakeMigrationRunner runner, List<string> events, TimeSpan? timeout = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:MigrateOnStartup"] = migrateOnStartup ? "true" : "false",
            ["Database:MigrationTimeout"] = (timeout ?? TimeSpan.FromMinutes(1)).ToString(),
        });
        builder.Logging.ClearProviders();
        builder.Services.AddHostedService(_ => new RecordingHostedService(events));
        builder.Services.AddDatabaseMigrations(builder.Configuration);
        builder.Services.AddSingleton<IMigrationRunner>(runner);
        return builder.Build();
    }
}
