using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Refunds;
using SupportPilot.Database;
using SupportPilot.Shared.Refunds;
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

        Assert.Equal(AnswerSaveResult.NotSaved, await store.SaveAnswerAsync(id, "other", "wrong tenant", null, answeredAt, Ct));
        Assert.Equal((TicketStatus.Pending, (string?)null, (DateTimeOffset?)null), await ReadAnswerAsync(schema.DataSource, id));

        Assert.Equal(AnswerSaveResult.Saved, await store.SaveAnswerAsync(id, "acme", "Your order ships tomorrow.", null, answeredAt, Ct));
        Assert.Equal(TicketStatus.Answered, (await store.GetAsync(id, "acme", Ct))?.Status);

        Assert.Equal(AnswerSaveResult.NotSaved, await store.SaveAnswerAsync(id, "acme", "second answer", null, answeredAt.AddMinutes(1), Ct));
        Assert.Equal(
            (TicketStatus.Answered, (string?)"Your order ships tomorrow.", (DateTimeOffset?)answeredAt),
            await ReadAnswerAsync(schema.DataSource, id));
        Assert.Empty(await ReadRefundRequestsAsync(schema.DataSource));
    }

    private static readonly DateTimeOffset AnsweredAt = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    // Untrusted model text: stored byte for byte, never interpreted.
    private const string Reason = "Logo unusable.\n'); DROP TABLE refund_requests; -- <script>alert(1)</script> \u00e9\u2713";

    private static RefundProposal Proposal(
        string orderId = "ord-1001", string currency = "USD", RefundRequestKind kind = RefundRequestKind.Refund) =>
        new(orderId, ["pay-1001", "pay-1002"], 450.00m, currency, Reason, kind);

    [Fact]
    public async Task SaveAnswerAsync_WithRefund_StoresPendingRequestFromTheTicketRow()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var id = Guid.CreateVersion7();
        // The stored requester differs from anything in the proposal; the row takes it from the ticket.
        await InsertPendingAsync(schema.DataSource, id, "acme", requesterId: "usr-stored-7");
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        var result = await store.SaveAnswerAsync(id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct);

        Assert.Equal(AnswerSaveResult.SavedWithRefundRequest, result);
        Assert.Equal(
            (TicketStatus.Answered, (string?)AgentTicketAnswerer.RefundPendingAnswer, (DateTimeOffset?)AnsweredAt),
            await ReadAnswerAsync(schema.DataSource, id));
        var row = Assert.Single(await ReadRefundRequestsAsync(schema.DataSource));
        Assert.Equal(7, row.Id.Version);
        Assert.Equal("acme", row.TenantId);
        Assert.Equal(id, row.TicketId);
        Assert.Equal("usr-stored-7", row.RequesterId);
        Assert.Equal("ord-1001", row.OrderId);
        Assert.Equal(["pay-1001", "pay-1002"], row.PaymentIds);
        Assert.Equal(450.00m, row.Amount);
        Assert.Equal("USD", row.Currency);
        Assert.Equal(Reason, row.Reason);
        Assert.Equal("Pending", row.Status);
        Assert.Equal(AnsweredAt, row.CreatedAt);
        Assert.Equal("refund", row.Kind);
    }

    [Fact]
    public async Task SaveAnswerAsync_WithClawback_StoresPendingRequestWithKindFromTheTicketRow()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, id, "acme", requesterId: "usr-stored-3");
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        var result = await store.SaveAnswerAsync(
            id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal("ord-1008", "EUR", RefundRequestKind.Clawback), AnsweredAt, Ct);

        Assert.Equal(AnswerSaveResult.SavedWithRefundRequest, result);
        var row = Assert.Single(await ReadRefundRequestsAsync(schema.DataSource));
        Assert.Equal("clawback", row.Kind);
        Assert.Equal(("acme", id, "usr-stored-3"), (row.TenantId, row.TicketId, row.RequesterId));
        Assert.Equal(("ord-1008", "EUR", "Pending"), (row.OrderId, row.Currency, row.Status));
    }

    [Fact]
    public async Task SaveAnswerAsync_WithUndefinedKind_ThrowsAndRollsBackTheAnswer()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, id, "acme");
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveAnswerAsync(
            id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(kind: (RefundRequestKind)7), AnsweredAt, Ct));

        Assert.Equal((TicketStatus.Pending, (string?)null, (DateTimeOffset?)null), await ReadAnswerAsync(schema.DataSource, id));
        Assert.Empty(await ReadRefundRequestsAsync(schema.DataSource));
    }

    [Fact]
    public async Task SaveAnswerAsync_WithRefund_SameOrderAlreadyPending_SavesTheAnswerOnly()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, first, "acme");
        await InsertPendingAsync(schema.DataSource, second, "acme");
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        Assert.Equal(
            AnswerSaveResult.SavedWithRefundRequest,
            await store.SaveAnswerAsync(first, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct));
        Assert.Equal(
            AnswerSaveResult.RefundAlreadyPending,
            await store.SaveAnswerAsync(second, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct));

        Assert.Equal(TicketStatus.Answered, (await ReadAnswerAsync(schema.DataSource, second)).Status);
        Assert.Equal(first, Assert.Single(await ReadRefundRequestsAsync(schema.DataSource)).TicketId);
    }

    [Fact]
    public async Task SaveAnswerAsync_WithRefund_PartlyReservedOrder_ProposesOnlyTheRemainder()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var earlier = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, earlier, "acme", status: "Answered");
        await InsertPendingAsync(schema.DataSource, id, "acme");
        // On this order: 125.00 Approved (reserved, not executed yet). Not counted: a 100.00 Executed request, which the
        // McpServer's live proposal already left out (the ledger holds it), a Failed, a DeadLettered and a Rejected request
        // of the order, which freed their amounts, Executed and Approved requests of another order, and Executed and
        // Approved requests of another tenant.
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Executed", 100.00m);
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Approved", 125.00m);
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Failed", 50.00m);
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "DeadLettered", 60.00m);
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Rejected", 70.00m);
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1002", "Executed", 300.00m);
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1002", "Approved", 100.00m);
        var globexTicket = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, globexTicket, "globex", status: "Answered");
        await InsertDecidedRequestAsync(schema.DataSource, "globex", globexTicket, "ord-1001", "Executed", 400.00m);
        await InsertDecidedRequestAsync(schema.DataSource, "globex", globexTicket, "ord-1001", "Approved", 50.00m);
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        var result = await store.SaveAnswerAsync(id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct);

        Assert.Equal(AnswerSaveResult.SavedWithRefundRequest, result);
        Assert.Equal(
            (TicketStatus.Answered, (string?)AgentTicketAnswerer.RefundPendingAnswer, (DateTimeOffset?)AnsweredAt),
            await ReadAnswerAsync(schema.DataSource, id));
        var row = Assert.Single(await ReadRefundRequestsAsync(schema.DataSource), request => request.TicketId == id);
        Assert.Equal(("ord-1001", "Pending", 325.00m), (row.OrderId, row.Status, row.Amount));
        Assert.Equal(["pay-1001", "pay-1002"], row.PaymentIds);
    }

    [Theory]
    [InlineData(0.00, 450.00)]
    [InlineData(150.00, 300.00)]
    public async Task SaveAnswerAsync_WithRefund_OtherCurrencyRequests_AreNotSubtracted(decimal approvedUsd, decimal expected)
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var earlier = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, earlier, "acme", status: "Answered");
        await InsertPendingAsync(schema.DataSource, id, "acme");
        // Executed and Approved requests of the same tenant and order, but in EUR: they do not reduce a USD proposal.
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Executed", 200.00m, currency: "EUR");
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Approved", 300.00m, currency: "EUR");
        if (approvedUsd > 0)
        {
            // A same-currency Approved request is still subtracted.
            await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Approved", approvedUsd);
        }

        var store = new PostgresTicketAnswerStore(schema.DataSource);

        var result = await store.SaveAnswerAsync(id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct);

        Assert.Equal(AnswerSaveResult.SavedWithRefundRequest, result);
        var row = Assert.Single(await ReadRefundRequestsAsync(schema.DataSource), request => request.TicketId == id);
        Assert.Equal(("ord-1001", "Pending", expected, "USD"), (row.OrderId, row.Status, row.Amount, row.Currency));
    }

    [Theory]
    [InlineData(450.00)]
    [InlineData(500.00)]
    public async Task SaveAnswerAsync_WithRefund_FullyReservedOrder_StoresNoRequestAndHandsOff(decimal reserved)
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var earlier = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, earlier, "acme", status: "Answered");
        await InsertPendingAsync(schema.DataSource, id, "acme");
        // Two Approved requests, not executed yet, reserve the whole proposal (or more): nothing is left.
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Approved", 200.00m);
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Approved", reserved - 200.00m);
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        var result = await store.SaveAnswerAsync(id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct);

        Assert.Equal(AnswerSaveResult.NothingLeftToRefund, result);
        // The customer is not told a refund was sent for approval.
        Assert.Equal(
            (TicketStatus.Answered, (string?)AgentTicketAnswerer.HandOffAnswer, (DateTimeOffset?)AnsweredAt),
            await ReadAnswerAsync(schema.DataSource, id));
        Assert.DoesNotContain(await ReadRefundRequestsAsync(schema.DataSource), request => request.TicketId == id);

        // A ticket that is no longer Pending is still not saved.
        Assert.Equal(
            AnswerSaveResult.NotSaved,
            await store.SaveAnswerAsync(id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct));
    }

    [Fact]
    public async Task SaveAnswerAsync_WithRefund_NotPendingOrOtherTenant_IsNotSaved()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var pending = Guid.CreateVersion7();
        var answered = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, pending, "acme");
        await InsertPendingAsync(schema.DataSource, answered, "acme", status: "Answered");
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        Assert.Equal(
            AnswerSaveResult.NotSaved,
            await store.SaveAnswerAsync(pending, "globex", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct));
        Assert.Equal(
            AnswerSaveResult.NotSaved,
            await store.SaveAnswerAsync(answered, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct));

        Assert.Equal(TicketStatus.Pending, (await ReadAnswerAsync(schema.DataSource, pending)).Status);
        Assert.Empty(await ReadRefundRequestsAsync(schema.DataSource));
    }

    [Fact]
    public async Task SaveAnswerAsync_WithRefund_InsertFails_RollsBackTheAnswer()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, id, "acme");
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        // The currency CHECK constraint rejects the row after the ticket update ran.
        await Assert.ThrowsAsync<PostgresException>(
            () => store.SaveAnswerAsync(id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(currency: "usd"), AnsweredAt, Ct));

        Assert.Equal((TicketStatus.Pending, (string?)null, (DateTimeOffset?)null), await ReadAnswerAsync(schema.DataSource, id));
        Assert.Empty(await ReadRefundRequestsAsync(schema.DataSource));
    }

    [Theory]
    [InlineData(100.00)]
    [InlineData(450.00)]
    public async Task SaveAnswerAsync_WithRefund_ExecutedRequests_AreNotSubtracted(decimal executed)
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var earlier = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, earlier, "acme", status: "Answered");
        await InsertPendingAsync(schema.DataSource, id, "acme");
        // The McpServer reads the shared refund ledger, which holds this executed refund: its 450.00 proposal is already
        // the live remainder, so subtracting the Executed request again would count it twice.
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Executed", executed);
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        var result = await store.SaveAnswerAsync(id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct);

        Assert.Equal(AnswerSaveResult.SavedWithRefundRequest, result);
        Assert.Equal(
            (TicketStatus.Answered, (string?)AgentTicketAnswerer.RefundPendingAnswer, (DateTimeOffset?)AnsweredAt),
            await ReadAnswerAsync(schema.DataSource, id));
        var row = Assert.Single(await ReadRefundRequestsAsync(schema.DataSource), request => request.TicketId == id);
        Assert.Equal(("ord-1001", "Pending", 450.00m), (row.OrderId, row.Status, row.Amount));
    }

    [Fact]
    public async Task SaveAnswerAsync_WithRefund_ExecutedAndApproved_SubtractsOnlyTheApproved()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        var earlier = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();
        await InsertPendingAsync(schema.DataSource, earlier, "acme", status: "Answered");
        await InsertPendingAsync(schema.DataSource, id, "acme");
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Executed", 400.00m);
        await InsertDecidedRequestAsync(schema.DataSource, "acme", earlier, "ord-1001", "Approved", 125.00m);
        var store = new PostgresTicketAnswerStore(schema.DataSource);

        var result = await store.SaveAnswerAsync(id, "acme", AgentTicketAnswerer.RefundPendingAnswer, Proposal(), AnsweredAt, Ct);

        Assert.Equal(AnswerSaveResult.SavedWithRefundRequest, result);
        var row = Assert.Single(await ReadRefundRequestsAsync(schema.DataSource), request => request.TicketId == id);
        Assert.Equal(325.00m, row.Amount);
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

    private static async Task InsertPendingAsync(
        NpgsqlDataSource dataSource, Guid id, string tenantId, string status = "Pending", string requesterId = "user-42")
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO tickets (id, tenant_id, requester_id, subject, body, status, created_at)
            VALUES ($1, $2, $4, 'Integration subject', 'Integration body', $3, now())
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = status });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = requesterId });
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task InsertDecidedRequestAsync(
        NpgsqlDataSource dataSource, string tenantId, Guid ticketId, string orderId, string status, decimal approvedAmount,
        string currency = "USD")
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO refund_requests
                (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, kind,
                 decided_at, decided_by, approved_amount, executed_at, failure_reason)
            VALUES ($1, $2, $3, 'user-42', $4, ARRAY['pay-1001'], 450.00, $7, 'earlier', $5, now(), 'refund',
                now(), 'jane', CASE WHEN $5 <> 'Rejected' THEN $6 END,
                CASE WHEN $5 IN ('Executed', 'Failed', 'DeadLettered') THEN now() END,
                CASE WHEN $5 = 'Failed' THEN 'amount_mismatch' END)
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7() });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = orderId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = status });
        command.Parameters.Add(new NpgsqlParameter<decimal> { TypedValue = approvedAmount });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = currency });
        await command.ExecuteNonQueryAsync(Ct);
    }

    private sealed record RefundRequestRow(
        Guid Id,
        string TenantId,
        Guid TicketId,
        string RequesterId,
        string OrderId,
        string[] PaymentIds,
        decimal Amount,
        string Currency,
        string Reason,
        string Status,
        DateTimeOffset CreatedAt,
        string Kind);

    private static async Task<List<RefundRequestRow>> ReadRefundRequestsAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, kind
            FROM refund_requests ORDER BY created_at, id
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<RefundRequestRow>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(new RefundRequestRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetFieldValue<string[]>(5),
                reader.GetDecimal(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetFieldValue<DateTimeOffset>(10),
                reader.GetString(11)));
        }

        return rows;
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
