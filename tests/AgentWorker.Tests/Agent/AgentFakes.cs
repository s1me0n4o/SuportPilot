using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Agent;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Guardrails;
using SupportPilot.AgentWorker.Retrieval;
using SupportPilot.AgentWorker.Tests.Answering;

namespace SupportPilot.AgentWorker.Tests.Agent;

/// <summary>
/// A tool session that records calls, returns configured outcomes, throws, or waits until cancelled.
/// </summary>
public sealed class FakeToolSession : IToolSession
{
    public sealed record ToolCall(string Name, IDictionary<string, object?>? Arguments);

    public IReadOnlyList<AITool> Tools { get; set; } = DefaultTools();

    /// <summary>The outcome for a call; the default returns a fixed ok text naming the tool.</summary>
    public Func<string, IDictionary<string, object?>?, ToolCallOutcome> Outcome { get; set; } =
        (name, _) => new ToolCallOutcome(false, $"{{\"tool\":\"{name}\"}}");

    public Exception? Throw { get; set; }

    public bool WaitUntilCancelled { get; set; }

    public List<ToolCall> Calls { get; } = [];

    public int DisposeCount { get; private set; }

    public static IReadOnlyList<AITool> DefaultTools() =>
        AgentTools.ReadTools.Select(name => (AITool)AIFunctionFactory.CreateDeclaration(
            name, $"Looks up {name}.", JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement)).ToList();

    public async Task<ToolCallOutcome> CallAsync(string name, IDictionary<string, object?>? arguments, CancellationToken cancellationToken)
    {
        Calls.Add(new ToolCall(name, arguments));
        if (WaitUntilCancelled)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        return Outcome(name, arguments);
    }

    public ValueTask DisposeAsync()
    {
        DisposeCount++;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Records the contexts it starts sessions for. Returns <see cref="Session"/> or throws.</summary>
public sealed class FakeToolSessionFactory : IToolSessionFactory
{
    public FakeToolSession Session { get; set; } = new();

    public Exception? Throw { get; set; }

    public List<AgentTicketContext> Contexts { get; } = [];

    /// <summary>Called when a session starts, so tests can check what happened before it.</summary>
    public Action? OnStart { get; set; }

    public Task<IToolSession> StartAsync(AgentTicketContext context, CancellationToken cancellationToken)
    {
        Contexts.Add(context);
        OnStart?.Invoke();
        if (Throw is not null)
        {
            throw Throw;
        }

        return Task.FromResult<IToolSession>(Session);
    }
}

/// <summary>
/// An McpServer process over in-memory streams. Records kills; <see cref="WaitForExitAsync"/> completes once the
/// process is killed or <see cref="Exit"/> is called.
/// </summary>
public sealed class FakeMcpServerProcess(Stream standardInput, Stream standardOutput) : IMcpServerProcess
{
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _kills;
    private int _disposals;

    public Stream StandardInput { get; } = standardInput;

    public Stream StandardOutput { get; } = standardOutput;

    public bool HasExited => _exited.Task.IsCompleted;

    public int Kills => Volatile.Read(ref _kills);

    public int Disposals => Volatile.Read(ref _disposals);

    public void Exit() => _exited.TrySetResult();

    public void Kill()
    {
        Interlocked.Increment(ref _kills);
        _exited.TrySetResult();
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken) => _exited.Task.WaitAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposals);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Passes everything to the inner stream and calls <paramref name="onDispose"/> when disposed.</summary>
public sealed class NotifyingStream(Stream inner, Action onDispose) : Stream
{
    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => inner.CanSeek;

    public override bool CanWrite => inner.CanWrite;

    public override long Length => inner.Length;

    public override long Position { get => inner.Position; set => inner.Position = value; }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(buffer, cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

    public override void SetLength(long value) => inner.SetLength(value);

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(buffer, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            onDispose();
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Returns the given process and records the contexts.</summary>
public sealed class FakeMcpServerProcessLauncher(IMcpServerProcess process) : IMcpServerProcessLauncher
{
    public ConcurrentQueue<AgentTicketContext> Contexts { get; } = new();

    public IMcpServerProcess Start(AgentTicketContext context)
    {
        Contexts.Enqueue(context);
        return process;
    }
}

public static class AgentTestFactory
{
    public static readonly ModelOptions Model = new()
    {
        Provider = "Anthropic",
        ModelId = "claude-test-model",
        ApiKey = "unused",
        MaxOutputTokens = 321,
    };

    public static AgentTicketAnswerer CreateAnswerer(
        IChatClient chatClient,
        IToolSessionFactory? sessionFactory = null,
        AgentOptions? agentOptions = null,
        ModelOptions? modelOptions = null,
        ILogger<AgentTicketAnswerer>? logger = null,
        IPolicySearchClient? policySearch = null,
        RetrievalOptions? retrievalOptions = null,
        IPromptInjectionScreen? screen = null) =>
        new(
            chatClient,
            sessionFactory ?? new FakeToolSessionFactory(),
            policySearch ?? new FakePolicySearchClient(),
            screen ?? new PatternPromptInjectionScreen(),
            Options.Create(modelOptions ?? Model),
            Options.Create(agentOptions ?? new AgentOptions()),
            Options.Create(retrievalOptions ?? new RetrievalOptions()),
            logger ?? NullLogger<AgentTicketAnswerer>.Instance);
}
