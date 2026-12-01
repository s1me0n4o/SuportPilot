using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RabbitMQ.Client;
using SupportPilot.Database;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

/// <summary>
/// Opt-in tests against the real PostgreSQL and RabbitMQ from infra/docker-compose.yml.
/// Run with SUPPORTPILOT_INTEGRATION_TESTS=1; override the connection strings with
/// ConnectionStrings__Postgres / ConnectionStrings__RabbitMq (for example when POSTGRES_PORT=55432).
/// The PostgreSQL tests work in a temporary schema (through the connection's search_path) that they
/// drop afterwards, so they never touch the dev tables in public and can start without a schema.
/// </summary>
public class TicketInfrastructureIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";

    private const string DefaultPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";
    private const string DefaultRabbitMq = "amqp://supportpilot:supportpilot@localhost:5672/";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PostgresStore_AddsPendingRow()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var ticket = NewTicket();
        var second = NewTicket();

        await new PostgresMigrationRunner(schema.DataSource, MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
            .MigrateAsync(Ct);
        await new PostgresTicketStore(schema.DataSource).AddAsync(ticket, Ct);
        await new PostgresTicketStore(schema.DataSource).AddAsync(second, Ct);

        Assert.Equal(ticket, await ReadTicketAsync(schema.DataSource, ticket.Id));
        Assert.Equal(second, await ReadTicketAsync(schema.DataSource, second.Id));
    }

    [Fact]
    public async Task PostgresStore_WithoutMigrations_Fails()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();

        var exception = await Assert.ThrowsAsync<PostgresException>(() =>
            new PostgresTicketStore(schema.DataSource).AddAsync(NewTicket(), Ct));

        Assert.Equal(PostgresErrorCodes.UndefinedTable, exception.SqlState);
        Assert.Equal("42P01", exception.SqlState);
    }

    [Fact]
    public async Task PostgresStore_GetAsync_ReturnsPendingTicketWithoutAnswer()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var ticket = NewTicket();
        await MigrateAsync(schema.DataSource);
        var store = new PostgresTicketStore(schema.DataSource);
        await store.AddAsync(ticket, Ct);

        Assert.Equal(new TicketView(ticket.Id, TicketStatus.Pending, null), await store.GetAsync(ticket.Id, ticket.TenantId, Ct));
    }

    [Fact]
    public async Task PostgresStore_GetAsync_ReturnsAnswerAndStatus()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var ticket = NewTicket();
        await MigrateAsync(schema.DataSource);
        var store = new PostgresTicketStore(schema.DataSource);
        await store.AddAsync(ticket, Ct);
        await using (var answer = schema.DataSource.CreateCommand(
            "UPDATE tickets SET status = 'Answered', answer = $2, answered_at = now() WHERE id = $1"))
        {
            answer.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticket.Id });
            answer.Parameters.Add(new NpgsqlParameter<string> { TypedValue = "Your order ships tomorrow. ✓" });
            await answer.ExecuteNonQueryAsync(Ct);
        }

        Assert.Equal(
            new TicketView(ticket.Id, TicketStatus.Answered, "Your order ships tomorrow. ✓"),
            await store.GetAsync(ticket.Id, ticket.TenantId, Ct));
    }

    [Fact]
    public async Task PostgresStore_GetAsync_OtherTenantOrUnknownId_ReturnsNull()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var ticket = NewTicket();
        await MigrateAsync(schema.DataSource);
        var store = new PostgresTicketStore(schema.DataSource);
        await store.AddAsync(ticket, Ct);

        Assert.Null(await store.GetAsync(ticket.Id, "other", Ct));
        Assert.Null(await store.GetAsync(Guid.CreateVersion7(), ticket.TenantId, Ct));
    }

    [Fact]
    public async Task RabbitMqPublisher_PublishesPersistentMessage()
    {
        SkipUnlessOptedIn();
        var connectionString = ConnectionString("RabbitMq", DefaultRabbitMq);
        var ticket = NewTicket();
        var message = new TicketSubmitted(ticket.Id, ticket.TenantId, ticket.RequesterId, ticket.Subject, ticket.Body, ticket.CreatedAt);

        await using (var publisher = new RabbitMqTicketPublisher(connectionString))
        {
            await publisher.PublishAsync(message, Ct);
        }

        var factory = new ConnectionFactory { Uri = new Uri(connectionString) };
        await using var connection = await factory.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Ct);

        BasicGetResult? found = null;
        var others = new List<ulong>();
        try
        {
            for (var attempt = 0; attempt < 200 && found is null; attempt++)
            {
                var result = await channel.BasicGetAsync(TicketQueues.Submitted, autoAck: false, Ct);
                if (result is null)
                {
                    await Task.Delay(50, Ct);
                }
                else if (result.BasicProperties.MessageId == ticket.Id.ToString())
                {
                    found = result;
                    await channel.BasicAckAsync(result.DeliveryTag, multiple: false, Ct);
                }
                else
                {
                    // Not ours: hold it unacked so the next get moves on, then requeue it below.
                    others.Add(result.DeliveryTag);
                }
            }
        }
        finally
        {
            foreach (var deliveryTag in others)
            {
                await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: true, CancellationToken.None);
            }
        }

        Assert.NotNull(found);
        Assert.True(found.BasicProperties.Persistent);
        Assert.Equal("application/json", found.BasicProperties.ContentType);
        Assert.Equal("ticket.submitted", found.BasicProperties.Type);
        Assert.Equal(message, TicketSubmitted.FromUtf8Json(found.Body.Span));
    }

    private static Task<IReadOnlyList<Migration>> MigrateAsync(NpgsqlDataSource dataSource) =>
        new PostgresMigrationRunner(dataSource, MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
            .MigrateAsync(Ct);

    private static void SkipUnlessOptedIn() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);

    private static string ConnectionString(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable($"ConnectionStrings__{name}");
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private static Ticket NewTicket()
    {
        // PostgreSQL stores microseconds: truncate so the read-back compares equal.
        var now = DateTimeOffset.UtcNow;
        var createdAt = new DateTimeOffset(now.Ticks - now.Ticks % 10, TimeSpan.Zero);
        return new Ticket(Guid.CreateVersion7(), "acme", "user-42", "Integration subject", "Integration body ✓", TicketStatus.Pending, createdAt);
    }

    private static async Task<Ticket?> ReadTicketAsync(NpgsqlDataSource dataSource, Guid id)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id, tenant_id, requester_id, subject, body, status, created_at FROM tickets WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        if (!await reader.ReadAsync(Ct))
        {
            return null;
        }

        return new Ticket(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            Enum.Parse<TicketStatus>(reader.GetString(5)),
            reader.GetFieldValue<DateTimeOffset>(6));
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
            var connectionString = ConnectionString("Postgres", DefaultPostgres);
            var admin = NpgsqlDataSource.Create(connectionString);
            var name = $"gw_test_{Guid.NewGuid():N}";
            await using (var create = admin.CreateCommand($"CREATE SCHEMA {name}"))
            {
                await create.ExecuteNonQueryAsync(Ct);
            }

            var builder = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = name };
            return new TempSchema(admin, name, NpgsqlDataSource.Create(builder.ConnectionString));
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
