using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.Database;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Answering;

/// <summary>
/// Opt-in tests against the real PostgreSQL from infra/docker-compose.yml.
/// Run with SUPPORTPILOT_INTEGRATION_TESTS=1; override the connection string with ConnectionStrings__Postgres.
/// Each test works in a temporary schema (through the connection's search_path) that it drops afterwards,
/// and applies the migrations there first.
/// </summary>
public class PostgresTicketAnswerStoreIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";
    private const string DefaultPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GetAsync_ReturnsStoredTicketWithTenantAndRequesterForOwnTenantAndNullOtherwise()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, id, "acme");
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        Assert.Equal(
            new StoredTicket("acme", "user-42", TicketStatus.Pending, "Integration subject", "Integration body"),
            await store.GetAsync(id, "acme", Ct));
        Assert.Null(await store.GetAsync(id, "other", Ct));
        Assert.Null(await store.GetAsync(Guid.CreateVersion7(), "acme", Ct));
    }

    [Fact]
    public async Task SaveAnswerAsync_UpdatesOnlyPendingRowOfTheTenant()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, id, "acme");
        var store = new PostgresTicketAnswerStore(schema.DataSource);
        var answeredAt = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

        Assert.False(await store.SaveAnswerAsync(id, "other", "wrong tenant", answeredAt, Ct));
        Assert.Equal((TicketStatus.Pending, (string?)null, (DateTimeOffset?)null), await ReadAnswerAsync(schema.DataSource, id));

        Assert.True(await store.SaveAnswerAsync(id, "acme", "Your order ships tomorrow.", answeredAt, Ct));
        Assert.Equal(TicketStatus.Answered, (await store.GetAsync(id, "acme", Ct))?.Status);

        Assert.False(await store.SaveAnswerAsync(id, "acme", "second answer", answeredAt.AddMinutes(1), Ct));
        Assert.Equal(
            (TicketStatus.Answered, (string?)"Your order ships tomorrow.", (DateTimeOffset?)answeredAt),
            await ReadAnswerAsync(schema.DataSource, id));
    }

    [Fact]
    public async Task GetAsync_UnknownStatusText_Throws()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, id, "acme", status: "Bogus");

        await Assert.ThrowsAsync<FormatException>(() => new PostgresTicketAnswerStore(schema.DataSource).GetAsync(id, "acme", Ct));
    }

    private static void SkipUnlessOptedIn() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);

    private static async Task InsertPendingAsync(NpgsqlDataSource dataSource, Guid id, string tenantId, string status = "Pending")
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO tickets (id, tenant_id, requester_id, subject, body, status, created_at)
            VALUES ($1, $2, 'user-42', 'Integration subject', 'Integration body', $3, now())
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = status });
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<(TicketStatus Status, string? Answer, DateTimeOffset? AnsweredAt)> ReadAnswerAsync(NpgsqlDataSource dataSource, Guid id)
    {
        await using var command = dataSource.CreateCommand("SELECT status, answer, answered_at FROM tickets WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (
            Enum.Parse<TicketStatus>(reader.GetString(0)),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2));
    }

    private sealed class TempSchema : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _admin;
        private readonly string _name;

        private TempSchema(NpgsqlDataSource admin, string name, NpgsqlDataSource dataSource)
        {
            _admin = admin;
            _name = name;
            DataSource = dataSource;
        }

        public NpgsqlDataSource DataSource { get; }

        public static async Task<TempSchema> CreateAsync()
        {
            var value = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
            var connectionString = string.IsNullOrWhiteSpace(value) ? DefaultPostgres : value;
            var admin = NpgsqlDataSource.Create(connectionString);
            var name = $"aw_test_{Guid.NewGuid():N}";
            await using (var create = admin.CreateCommand($"CREATE SCHEMA {name}"))
            {
                await create.ExecuteNonQueryAsync(Ct);
            }

            var builder = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = name };
            var schema = new TempSchema(admin, name, NpgsqlDataSource.Create(builder.ConnectionString));
            await new PostgresMigrationRunner(schema.DataSource, MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
                .MigrateAsync(Ct);
            return schema;
        }

        public async ValueTask DisposeAsync()
        {
            await DataSource.DisposeAsync();
            await using (var drop = _admin.CreateCommand($"DROP SCHEMA IF EXISTS {_name} CASCADE"))
            {
                await drop.ExecuteNonQueryAsync(CancellationToken.None);
            }

            await _admin.DisposeAsync();
        }
    }
}
