using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SupportPilot.Database.Tests;

/// <summary>Records calls; can return, throw or hang until cancelled. Shares a sequence with other recorders.</summary>
internal sealed class FakeMigrationRunner : IMigrationRunner
{
    private readonly List<string>? _events;
    private int _calls;

    public FakeMigrationRunner(List<string>? events = null)
    {
        _events = events;
    }

    public int Calls => _calls;

    public Exception? ExceptionToThrow { get; init; }

    public bool HangUntilCancelled { get; init; }

    public bool ObservedCancellation { get; private set; }

    public IReadOnlyList<Migration> Result { get; init; } = [];

    public async Task<IReadOnlyList<Migration>> MigrateAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        if (_events is not null)
        {
            lock (_events)
            {
                _events.Add("migrate");
            }
        }

        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        if (HangUntilCancelled)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                ObservedCancellation = true;
                throw;
            }
        }

        return Result;
    }
}

internal sealed class RecordingHostedService : IHostedService
{
    private readonly List<string> _events;

    public RecordingHostedService(List<string> events)
    {
        _events = events;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_events)
        {
            _events.Add("start");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class RecordingLoggerProvider : ILoggerProvider
{
    private readonly List<(string Category, LogLevel Level, string Message, Exception? Exception)> _entries = [];

    public IReadOnlyList<(string Category, LogLevel Level, string Message, Exception? Exception)> Entries
    {
        get
        {
            lock (_entries)
            {
                return _entries.ToArray();
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(RecordingLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (provider._entries)
            {
                provider._entries.Add((category, logLevel, formatter(state, exception), exception));
            }
        }
    }
}
