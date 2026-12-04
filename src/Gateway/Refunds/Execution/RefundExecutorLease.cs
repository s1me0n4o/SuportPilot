using Npgsql;

namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// A database-wide lease that only one Gateway at a time can hold: it keeps refund execution through an
/// <see cref="Marketplace.IProcessLocalRefundWriter"/> to a single process. Disposing it releases the lease.
/// </summary>
public interface IRefundExecutorLease : IAsyncDisposable
{
    /// <summary>
    /// True while this instance holds the lease (taking it when free), false while another instance holds it. A
    /// database failure throws.
    /// </summary>
    Task<bool> TryHoldAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The lease as a PostgreSQL session-level advisory lock on <see cref="AdvisoryLockKey"/>, held by one dedicated
/// connection: <c>pg_try_advisory_lock</c> is called once, and later calls only check (<c>SELECT 1</c>) that the
/// connection is still alive. When it broke, the server dropped the lock with the session, so a new connection tries to
/// take it again.
/// </summary>
/// <remarks>
/// The lease opens its connections from its own data source with pooling off, so closing a connection always ends its
/// session: when <c>pg_advisory_unlock</c> fails, the lock still goes with the session instead of staying on a pooled
/// connection.
/// </remarks>
public sealed class PostgresRefundExecutorLease : IRefundExecutorLease
{
    /// <summary>"SuppRfnd": distinct from the migration runner's key.</summary>
    public const long AdvisoryLockKey = 0x5375_7070_5266_6E64;

    private readonly NpgsqlDataSource _dataSource;
    private readonly Func<NpgsqlConnection, Task> _unlock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NpgsqlConnection? _connection;
    private bool _disposed;

    public PostgresRefundExecutorLease(string connectionString)
        : this(connectionString, UnlockAsync)
    {
    }

    /// <summary>For tests: <paramref name="unlock"/> replaces the <c>pg_advisory_unlock</c> call.</summary>
    internal PostgresRefundExecutorLease(string connectionString, Func<NpgsqlConnection, Task> unlock)
    {
        _dataSource = NpgsqlDataSource.Create(UnpooledConnectionString(connectionString));
        _unlock = unlock;
    }

    /// <summary>For tests: the settings of the data source <see cref="TryHoldAsync"/> opens its connections from.</summary>
    internal NpgsqlConnectionStringBuilder DataSourceSettings => new(_dataSource.ConnectionString);

    /// <summary>The connection string with pooling turned off, whatever it said.</summary>
    internal static string UnpooledConnectionString(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

    public async Task<bool> TryHoldAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_connection is not null)
            {
                try
                {
                    await using var ping = new NpgsqlCommand("SELECT 1", _connection);
                    await ping.ExecuteScalarAsync(cancellationToken);
                    return true;
                }
                catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException
                    && !cancellationToken.IsCancellationRequested)
                {
                    // The connection broke and the server released the lock with it: take it again on a new connection.
                    await CloseAsync();
                }
            }

            var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            try
            {
                await using var tryLock = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection);
                tryLock.Parameters.Add(new NpgsqlParameter<long> { TypedValue = AdvisoryLockKey });
                if (await tryLock.ExecuteScalarAsync(cancellationToken) is true)
                {
                    _connection = connection;
                    return true;
                }
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }

            await connection.DisposeAsync();
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                await CloseAsync();
            }
            finally
            {
                await _dataSource.DisposeAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // Releases the lock explicitly, then closes the connection. The connection is not pooled, so closing it ends the
    // session and with it the lock, also when the unlock failed.
    private async Task CloseAsync()
    {
        var connection = _connection;
        _connection = null;
        if (connection is null)
        {
            return;
        }

        try
        {
            if (connection.State == System.Data.ConnectionState.Open)
            {
                await _unlock(connection);
            }
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            // A broken session already lost the lock on the server; closing an open one below drops it.
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    private static async Task UnlockAsync(NpgsqlConnection connection)
    {
        await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", connection);
        unlock.Parameters.Add(new NpgsqlParameter<long> { TypedValue = AdvisoryLockKey });
        await unlock.ExecuteScalarAsync();
    }
}
