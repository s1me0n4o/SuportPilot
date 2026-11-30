using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SupportPilot.Database.Tests;

public class MigrationCommandTests
{
    private const string Category = "SupportPilot.Database.MigrationCommand";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "migrate" }, true)]
    [InlineData(new[] { "migrate", "x" }, false)]
    [InlineData(new[] { "MIGRATE" }, false)]
    [InlineData(new[] { "--migrate" }, false)]
    public void IsRequested_OnlyForExactlyMigrate(string[] args, bool expected)
    {
        Assert.Equal(expected, MigrationCommand.IsRequested(args));
        Assert.Equal("migrate", MigrationCommand.Name);
    }

    [Fact]
    public async Task Success_Returns0()
    {
        var runner = new FakeMigrationRunner();
        var logs = new RecordingLoggerProvider();
        await using var services = BuildServices(runner, logs);

        var exitCode = await MigrationCommand.RunAsync(services, Ct);

        Assert.Equal(0, exitCode);
        Assert.Equal(1, runner.Calls);
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task RunnerThrows_Returns1AndLogsError()
    {
        var failure = new InvalidOperationException("boom");
        var runner = new FakeMigrationRunner { ExceptionToThrow = failure };
        var logs = new RecordingLoggerProvider();
        await using var services = BuildServices(runner, logs);

        var exitCode = await MigrationCommand.RunAsync(services, Ct);

        Assert.Equal(1, exitCode);
        var error = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Equal(Category, error.Category);
        Assert.Same(failure, error.Exception);
    }

    [Fact]
    public async Task RunnerHangs_Returns1AfterTimeout()
    {
        var runner = new FakeMigrationRunner { HangUntilCancelled = true };
        var logs = new RecordingLoggerProvider();
        await using var services = BuildServices(runner, logs, timeout: "00:00:00.100");

        var stopwatch = Stopwatch.StartNew();
        var exitCode = await MigrationCommand.RunAsync(services, Ct);
        stopwatch.Stop();

        Assert.Equal(1, exitCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Took {stopwatch.Elapsed}.");
        var error = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Equal(Category, error.Category);
        var timeout = Assert.IsType<TimeoutException>(error.Exception);
        Assert.Contains("Database:MigrationTimeout", timeout.Message);
    }

    [Fact]
    public async Task InvalidTimeout_Returns1()
    {
        var runner = new FakeMigrationRunner();
        await using var services = BuildServices(runner, new RecordingLoggerProvider(), timeout: "00:00:00");

        Assert.Equal(1, await MigrationCommand.RunAsync(services, Ct));
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task NothingRegistered_Returns1WithoutThrowing()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();

        Assert.Equal(1, await MigrationCommand.RunAsync(services, Ct));
    }

    private static ServiceProvider BuildServices(FakeMigrationRunner runner, RecordingLoggerProvider logs, string? timeout = null)
    {
        var settings = new Dictionary<string, string?>();
        if (timeout is not null)
        {
            settings["Database:MigrationTimeout"] = timeout;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddDatabaseMigrations(configuration);
        services.AddSingleton<IMigrationRunner>(runner);
        return services.BuildServiceProvider();
    }
}
