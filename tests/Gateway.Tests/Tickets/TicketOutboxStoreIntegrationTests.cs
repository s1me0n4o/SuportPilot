using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SupportPilot.Database;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Gateway.Tickets.Outbox;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

/// <summary>
/// Opt-in tests of <see cref="PostgresTicketOutboxStore"/>, <see cref="PostgresTicketStore.MarkPublishedAsync"/> and
/// migration 0013 against the real PostgreSQL from infra/docker-compose.yml. Run with SUPPORTPILOT_INTEGRATION_TESTS=1;
/// override the connection string with ConnectionStrings__Postgres. Each test works in a temporary schema that it drops.
/// </summary>
public class TicketOutboxStoreIntegrationTests
{
    private static readonly DateTimeOffset Cutoff = OutboxTempSchema.Truncate(DateTimeOffset.UtcNow.AddMinutes(-1));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Claim_ReturnsPendingUnpublishedTicketsAtOrBeforeCutoff_OldestFirst_AtMostBatchSize()
    {
        OutboxTempSchema.SkipUnlessOptedIn();
        await using var schema = await OutboxTempSchema.CreateAsync();
        await schema.MigrateAsync();
        var ticketStore = new PostgresTicketStore(schema.DataSource);
        var oldest = await AddAsync(ticketStore, Cutoff.AddMinutes(-5), "acme");
        // Two tickets with the same created_at come in id order, not insertion order. Two v7 ids made in the same
        // millisecond differ only in random bits, so order the pair the way PostgreSQL compares uuids (byte by byte,
        // the same as the ordinal order of the lowercase hex strings).
        var sameTime = Cutoff.AddMinutes(-3);
        var (sameFirst, sameSecond) = InUuidOrder(Guid.CreateVersion7(), Guid.CreateVersion7());
        var sameB = await AddAsync(ticketStore, sameTime, "globex", sameSecond);
        var sameA = await AddAsync(ticketStore, sameTime, "acme", sameFirst);
        var atCutoff = await AddAsync(ticketStore, Cutoff, "acme");
        await AddAsync(ticketStore, Cutoff.AddTicks(10), "acme");
        var published = await AddAsync(ticketStore, Cutoff.AddMinutes(-4), "acme");
        await ticketStore.MarkPublishedAsync(published.TicketId, DateTimeOffset.UtcNow, Ct);
        var answered = await AddAsync(ticketStore, Cutoff.AddMinutes(-6), "acme");
        await schema.ExecuteAsync($"UPDATE tickets SET status = 'Answered', answer = 'a', answered_at = now() WHERE id = '{answered.TicketId}'");

        var store = new PostgresTicketOutboxStore(schema.DataSource);
        await using (var all = await store.ClaimAsync(Cutoff, 10, Ct))
        {
            Assert.Equal([oldest, sameA, sameB, atCutoff], all.Tickets);
        }

        await using var two = await store.ClaimAsync(Cutoff, 2, Ct);
        Assert.Equal([oldest, sameA], two.Tickets);
    }

    [Fact]
    public async Task Claim_SecondConcurrentClaim_SkipsLockedRows()
    {
        OutboxTempSchema.SkipUnlessOptedIn();
        await using var schema = await OutboxTempSchema.CreateAsync();
        await schema.MigrateAsync();
        var ticketStore = new PostgresTicketStore(schema.DataSource);
        var first = await AddAsync(ticketStore, Cutoff.AddMinutes(-3), "acme");
        var second = await AddAsync(ticketStore, Cutoff.AddMinutes(-2), "acme");
        var third = await AddAsync(ticketStore, Cutoff.AddMinutes(-1), "acme");
        var store = new PostgresTicketOutboxStore(schema.DataSource);

        await using var held = await store.ClaimAsync(Cutoff, 2, Ct);
        await using (var other = await store.ClaimAsync(Cutoff, 10, Ct))
        {
            Assert.Equal([first, second], held.Tickets);
            Assert.Equal([third], other.Tickets);
        }
    }

    [Fact]
    public async Task MarkAndCommit_SetsPublishedAt_AndTheTicketIsNotClaimedAgain()
    {
        OutboxTempSchema.SkipUnlessOptedIn();
        await using var schema = await OutboxTempSchema.CreateAsync();
        await schema.MigrateAsync();
        var ticketStore = new PostgresTicketStore(schema.DataSource);
        var marked = await AddAsync(ticketStore, Cutoff.AddMinutes(-2), "acme");
        var unmarked = await AddAsync(ticketStore, Cutoff.AddMinutes(-1), "acme");
        var store = new PostgresTicketOutboxStore(schema.DataSource);
        var publishedAt = OutboxTempSchema.Truncate(DateTimeOffset.UtcNow);

        await using (var batch = await store.ClaimAsync(Cutoff, 10, Ct))
        {
            await batch.MarkPublishedAsync(marked.TicketId, publishedAt, Ct);
            await batch.CommitAsync(Ct);
        }

        Assert.Equal(publishedAt, await schema.ReadPublishedAtAsync(marked.TicketId));
        Assert.Null(await schema.ReadPublishedAtAsync(unmarked.TicketId));
        await using var next = await store.ClaimAsync(Cutoff, 10, Ct);
        Assert.Equal([unmarked], next.Tickets);
    }

    [Fact]
    public async Task DisposeWithoutCommit_LeavesPublishedAtNull()
    {
        OutboxTempSchema.SkipUnlessOptedIn();
        await using var schema = await OutboxTempSchema.CreateAsync();
        await schema.MigrateAsync();
        var ticket = await AddAsync(new PostgresTicketStore(schema.DataSource), Cutoff.AddMinutes(-1), "acme");
        var store = new PostgresTicketOutboxStore(schema.DataSource);

        await using (var batch = await store.ClaimAsync(Cutoff, 10, Ct))
        {
            await batch.MarkPublishedAsync(ticket.TicketId, DateTimeOffset.UtcNow, Ct);
        }

        Assert.Null(await schema.ReadPublishedAtAsync(ticket.TicketId));
        await using var again = await store.ClaimAsync(Cutoff, 10, Ct);
        Assert.Equal([ticket], again.Tickets);
    }

    [Fact]
    public async Task Migration13_MarksExistingTicketsPublished_NewTicketsStayUnpublished()
    {
        OutboxTempSchema.SkipUnlessOptedIn();
        await using var schema = await OutboxTempSchema.CreateAsync();
        await schema.MigrateAsync(MigrationCatalog.Embedded.Take(12).ToList());
        var existing = Guid.CreateVersion7();
        var createdAt = Cutoff.AddDays(-1);
        await schema.ExecuteAsync(
            "INSERT INTO tickets (id, tenant_id, requester_id, subject, body, status, created_at) "
            + $"VALUES ('{existing}', 'acme', 'user-42', 's', 'b', 'Pending', '{createdAt:O}')");

        Assert.Equal([13], (await schema.MigrateAsync()).Select(migration => migration.Version));

        Assert.Equal(createdAt, await schema.ReadPublishedAtAsync(existing));
        var store = new PostgresTicketOutboxStore(schema.DataSource);
        await using (var batch = await store.ClaimAsync(Cutoff, 10, Ct))
        {
            Assert.Empty(batch.Tickets);
        }

        var added = await AddAsync(new PostgresTicketStore(schema.DataSource), Cutoff.AddMinutes(-1), "acme");
        Assert.Null(await schema.ReadPublishedAtAsync(added.TicketId));
    }

    [Fact]
    public async Task TicketStore_MarkPublishedAsync_SetsItOnce()
    {
        OutboxTempSchema.SkipUnlessOptedIn();
        await using var schema = await OutboxTempSchema.CreateAsync();
        await schema.MigrateAsync();
        var ticketStore = new PostgresTicketStore(schema.DataSource);
        var ticket = await AddAsync(ticketStore, Cutoff, "acme");
        var first = OutboxTempSchema.Truncate(DateTimeOffset.UtcNow);

        Assert.Null(await schema.ReadPublishedAtAsync(ticket.TicketId));
        await ticketStore.MarkPublishedAsync(ticket.TicketId, first, Ct);
        await ticketStore.MarkPublishedAsync(ticket.TicketId, first.AddMinutes(1), Ct);
        // An unknown id is a no-op.
        await ticketStore.MarkPublishedAsync(Guid.CreateVersion7(), first, Ct);

        Assert.Equal(first, await schema.ReadPublishedAtAsync(ticket.TicketId));
    }

    /// <summary>The two ids with the smaller one in PostgreSQL's uuid order first.</summary>
    private static (Guid First, Guid Second) InUuidOrder(Guid a, Guid b) =>
        string.CompareOrdinal(a.ToString(), b.ToString()) <= 0 ? (a, b) : (b, a);

    private static async Task<TicketSubmitted> AddAsync(PostgresTicketStore store, DateTimeOffset createdAt, string tenantId, Guid? id = null)
    {
        var ticket = new Ticket(
            id ?? Guid.CreateVersion7(), tenantId, "user-42", "Outbox subject", "Outbox body ✓", TicketStatus.Pending, createdAt);
        await store.AddAsync(ticket, Ct);
        return new TicketSubmitted(ticket.Id, ticket.TenantId, ticket.RequesterId, ticket.Subject, ticket.Body, ticket.CreatedAt);
    }
}

/// <summary>A temporary schema (through the connection's search_path) for the opt-in outbox tests; dropped on dispose.</summary>
internal sealed class OutboxTempSchema : IAsyncDisposable
{
    public const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";

    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";

    private const string DefaultPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";

    private readonly NpgsqlDataSource _admin;
    private readonly string _name;

    private OutboxTempSchema(NpgsqlDataSource admin, string name, NpgsqlDataSource dataSource)
    {
        _admin = admin;
        _name = name;
        DataSource = dataSource;
    }

    public NpgsqlDataSource DataSource { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static void SkipUnlessOptedIn() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);

    /// <summary>PostgreSQL stores microseconds: truncate so a read-back compares equal.</summary>
    public static DateTimeOffset Truncate(DateTimeOffset value) =>
        new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);

    public static async Task<OutboxTempSchema> CreateAsync()
    {
        var value = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres");
        var connectionString = string.IsNullOrWhiteSpace(value) ? DefaultPostgres : value;
        var admin = NpgsqlDataSource.Create(connectionString);
        var name = $"gw_outbox_test_{Guid.NewGuid():N}";
        await using (var create = admin.CreateCommand($"CREATE SCHEMA {name}"))
        {
            await create.ExecuteNonQueryAsync(Ct);
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = name };
        return new OutboxTempSchema(admin, name, NpgsqlDataSource.Create(builder.ConnectionString));
    }

    public Task<IReadOnlyList<Migration>> MigrateAsync(IReadOnlyList<Migration>? migrations = null) =>
        new PostgresMigrationRunner(DataSource, migrations ?? MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
            .MigrateAsync(Ct);

    public async Task ExecuteAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    public async Task<DateTimeOffset?> ReadPublishedAtAsync(Guid id)
    {
        await using var command = DataSource.CreateCommand("SELECT published_at FROM tickets WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        var result = await command.ExecuteScalarAsync(Ct);
        return result is DateTime dateTime ? new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)) : null;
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
