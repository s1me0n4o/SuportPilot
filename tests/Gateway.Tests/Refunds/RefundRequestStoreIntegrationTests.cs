using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using SupportPilot.Database;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Refunds;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// Opt-in tests against the real PostgreSQL from infra/docker-compose.yml, in the same way as
/// <c>TicketInfrastructureIntegrationTests</c>: run with SUPPORTPILOT_INTEGRATION_TESTS=1, override the connection
/// string with ConnectionStrings__Postgres. Each test works in a temporary schema that it drops afterwards.
/// </summary>
public class RefundRequestStoreIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";
    private const string DefaultPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migration_EnforcesOnePendingPerOrderAndDecisionColumns()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");

        var first = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1001", "Pending", Utc());

        // A second Pending request for the same tenant and order breaks the partial unique index.
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1001", "Pending", Utc()));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

        // Another tenant's Pending request for the same order id is fine.
        var otherTicket = await AddTicketAsync(schema.DataSource, "globex");
        await InsertAsync(schema.DataSource, "globex", otherTicket, "ord-1001", "Pending", Utc());

        // Once the first is decided, a new Pending request for the order is allowed.
        var decided = await Store(schema.DataSource).DecideAsync(Command(first, "acme", RefundAction.Reject, "jane"), Ct);
        Assert.IsType<RefundDecisionResult.Decided>(decided);
        await InsertAsync(schema.DataSource, "acme", ticket, "ord-1001", "Pending", Utc());

        // A decided row needs decided_at and decided_by; a Pending row must have neither.
        var undecided = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1002", "Approved", Utc()));
        Assert.Equal(PostgresErrorCodes.CheckViolation, undecided.SqlState);
        var pendingWithDecision = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1003", "Pending", Utc(), decidedAt: Utc(), decidedBy: "someone"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, pendingWithDecision.SqlState);

        // Status, amount and currency are checked; the ticket must exist.
        var unknownStatus = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1004", "Done", Utc(), decidedAt: Utc(), decidedBy: "someone"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, unknownStatus.SqlState);
        var zeroAmount = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1005", "Pending", Utc(), amount: 0m));
        Assert.Equal(PostgresErrorCodes.CheckViolation, zeroAmount.SqlState);
        var badCurrency = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", ticket, "ord-1006", "Pending", Utc(), currency: "usd"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, badCurrency.SqlState);
        var noTicket = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertAsync(schema.DataSource, "acme", Guid.CreateVersion7(), "ord-1007", "Pending", Utc()));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, noTicket.SqlState);
    }

    [Fact]
    public async Task ListPending_ReturnsOwnTenantPendingOldestFirstUpToLimit()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var otherTicket = await AddTicketAsync(schema.DataSource, "globex");
        var start = Utc();

        var newer = await InsertAsync(schema.DataSource, "acme", ticket, "ord-2", "Pending", start.AddMinutes(2));
        var older = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", start.AddMinutes(1));
        var newest = await InsertAsync(schema.DataSource, "acme", ticket, "ord-3", "Pending", start.AddMinutes(3));
        await InsertAsync(schema.DataSource, "acme", ticket, "ord-4", "Approved", start, decidedAt: start, decidedBy: "someone");
        await InsertAsync(schema.DataSource, "globex", otherTicket, "ord-1", "Pending", start);
        var store = Store(schema.DataSource);

        var all = await store.ListPendingAsync("acme", 100, Ct);
        var limited = await store.ListPendingAsync("acme", 2, Ct);

        Assert.Equal([older, newer, newest], all.Select(request => request.Id));
        Assert.Equal([older, newer], limited.Select(request => request.Id));
        var first = all[0];
        Assert.Equal(ticket, first.TicketId);
        Assert.Equal("usr-1001", first.RequesterId);
        Assert.Equal("ord-1", first.OrderId);
        Assert.Equal(["pay-1", "pay-2"], first.PaymentIds);
        Assert.Equal(450.00m, first.Amount);
        Assert.Equal("USD", first.Currency);
        Assert.Equal("Wrong logo ✓", first.Reason);
        Assert.Equal(RefundRequestStatus.Pending, first.Status);
        Assert.Equal(RefundRequestKind.Refund, first.Kind);
        Assert.Equal(start.AddMinutes(1), first.CreatedAt);
        Assert.Null(first.DecidedAt);
        Assert.Null(first.DecidedBy);
        Assert.Empty(first.ApprovedBy);
        Assert.Null(first.ApprovedAmount);
    }

    [Fact]
    public async Task Clawback_ListsItsKindAndNeedsTwoDifferentApproversWithoutThresholds()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var clawback = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1008", "Pending", Utc(), 250.00m, "EUR", kind: "clawback");
        // No thresholds at all: a refund would be approved by one approver.
        var store = Store(schema.DataSource);
        var start = Utc();

        Assert.Equal([RefundRequestKind.Clawback], (await store.ListPendingAsync("acme", 100, Ct)).Select(request => request.Kind));

        var first = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(clawback, "acme", RefundAction.Approve, "jane", "key-jane", start), Ct)).Request;
        var same = await store.DecideAsync(Command(clawback, "acme", RefundAction.Approve, "jane", "key-jane", start.AddMinutes(1)), Ct);
        var second = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(clawback, "acme", RefundAction.Approve, "john", "key-john", start.AddMinutes(2)), Ct)).Request;

        Assert.Equal((RefundRequestStatus.Pending, RefundRequestKind.Clawback), (first.Status, first.Kind));
        Assert.IsType<RefundDecisionResult.SameApprover>(same);
        Assert.Equal((RefundRequestStatus.Approved, RefundRequestKind.Clawback, "john"), (second.Status, second.Kind, second.DecidedBy));
        Assert.Equal(["jane", "john"], second.ApprovedBy);
        Assert.Equal(("Approved", "john"), await ReadRequestAsync(schema.DataSource, clawback));
    }

    [Fact]
    public async Task ListPending_CorruptKind_Throws()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");

        // The check constraint keeps an unknown kind out of the table.
        var refused = await Assert.ThrowsAsync<PostgresException>(
            () => InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc(), kind: "partial"));
        Assert.Equal("refund_requests_kind_check", refused.ConstraintName);
        Assert.Empty(await Store(schema.DataSource).ListPendingAsync("acme", 100, Ct));

        // Should a corrupt row get in anyway (here: the check dropped in this temporary schema), the list still fails
        // closed, and the error names the row so it is quick to find.
        await using (var drop = schema.DataSource.CreateCommand("ALTER TABLE refund_requests DROP CONSTRAINT refund_requests_kind_check"))
        {
            await drop.ExecuteNonQueryAsync(Ct);
        }

        var corrupt = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc(), kind: "partial");
        var failed = await Assert.ThrowsAsync<FormatException>(() => Store(schema.DataSource).ListPendingAsync("acme", 100, Ct));
        Assert.Contains(corrupt.ToString(), failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("partial", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_ByColumnName_WhateverTheColumnOrder()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var createdAt = Utc();
        var decidedAt = createdAt.AddMinutes(5);
        var id = await InsertAsync(
            schema.DataSource, "acme", ticket, "ord-1", "Approved", createdAt, 250.00m, "EUR", decidedAt, "jane", kind: "clawback",
            approvedAmount: 100.00m);

        // The columns reversed, with an extra column first: a positional read would take every value from the wrong column.
        await using (var command = schema.DataSource.CreateCommand("""
            SELECT 'extra' AS extra, approved_amount, kind, decided_by, decided_at, created_at, status, reason, currency, amount, payment_ids,
                order_id, requester_id, ticket_id, id
            FROM refund_requests WHERE id = $1
            """))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));

            var view = await PostgresRefundRequestStore.ReadAsync(reader, ["jane"], 99.00m, 10.00m, 20.00m, Ct);

            Assert.Equal(id, view.Id);
            Assert.Equal(ticket, view.TicketId);
            Assert.Equal("usr-1001", view.RequesterId);
            Assert.Equal("ord-1", view.OrderId);
            Assert.Equal(["pay-1", "pay-2"], view.PaymentIds);
            Assert.Equal(250.00m, view.Amount);
            Assert.Equal("EUR", view.Currency);
            Assert.Equal("Wrong logo ✓", view.Reason);
            Assert.Equal(RefundRequestStatus.Approved, view.Status);
            Assert.Equal(RefundRequestKind.Clawback, view.Kind);
            Assert.Equal(createdAt, view.CreatedAt);
            Assert.Equal(decidedAt, view.DecidedAt);
            Assert.Equal("jane", view.DecidedBy);
            Assert.Equal(["jane"], view.ApprovedBy);
            // The row's approved amount wins over the first approval's.
            Assert.Equal(100.00m, view.ApprovedAmount);
            // The order amounts are the caller's.
            Assert.Equal((10.00m, 20.00m), (view.OrderExecutedAmount, view.OrderReservedAmount));
        }

        // A column missing from the query fails loudly instead of reading another column's value.
        await using (var command = schema.DataSource.CreateCommand(
            "SELECT id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, decided_at, decided_by FROM refund_requests WHERE id = $1"))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));

            await Assert.ThrowsAsync<IndexOutOfRangeException>(() => PostgresRefundRequestStore.ReadAsync(reader, [], null, 0m, 0m, Ct));
        }
    }

    [Fact]
    public async Task ListPending_IncludesApproversInOrder()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var untouched = await InsertAsync(schema.DataSource, "acme", ticket, "ord-2", "Pending", Utc().AddMinutes(1));
        // Above the threshold, one approval leaves the request Pending with its approver listed.
        var store = Store(schema.DataSource, threshold: 100m);
        var start = Utc();

        Assert.IsType<RefundDecisionResult.Decided>(await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", at: start), Ct));

        var pending = await store.ListPendingAsync("acme", 100, Ct);
        Assert.Equal([id, untouched], pending.Select(request => request.Id));
        Assert.Equal(["jane"], pending[0].ApprovedBy);
        Assert.Empty(pending[1].ApprovedBy);
        // The first approval approved the full amount; the other has no approval yet.
        Assert.Equal([450.00m, null], pending.Select(request => request.ApprovedAmount));
    }

    [Fact]
    public async Task Decide_ChangesOnlyAPendingRowOfTheTenant()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = Store(schema.DataSource);
        var decidedAt = Utc();

        var otherTenant = await store.DecideAsync(Command(id, "globex", RefundAction.Approve, "greta", "globex-approver", decidedAt), Ct);
        var unknown = await store.DecideAsync(Command(Guid.CreateVersion7(), "acme", RefundAction.Approve, "jane", at: decidedAt), Ct);
        var approved = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "acme-approver-key", decidedAt), Ct);
        var again = await store.DecideAsync(Command(id, "acme", RefundAction.Reject, "john", "acme-other-key", decidedAt.AddMinutes(1)), Ct);

        Assert.IsType<RefundDecisionResult.NotFound>(otherTenant);
        Assert.IsType<RefundDecisionResult.NotFound>(unknown);
        var decided = Assert.IsType<RefundDecisionResult.Decided>(approved).Request;
        // decided_by names the person who holds the key, not the key.
        Assert.Equal((id, RefundRequestStatus.Approved, decidedAt, "jane"), (decided.Id, decided.Status, decided.DecidedAt, decided.DecidedBy));
        Assert.Equal(["jane"], decided.ApprovedBy);
        Assert.Equal(("Approved", "jane"), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal(RefundRequestStatus.Approved, Assert.IsType<RefundDecisionResult.AlreadyDecided>(again).Current);
        Assert.Empty(await store.ListPendingAsync("acme", 100, Ct));

        // Only the applied approval is audited: not the 404s and not the 409.
        var decision = Assert.Single(await ReadDecisionsAsync(schema.DataSource));
        Assert.Equal(
            new Decision("acme", id, "Approve", "jane", "acme-approver-key", decidedAt, 450.00m, "USD", "Approved", 450.00m),
            decision);
    }

    [Theory]
    [InlineData(RefundAction.Approve, "Approved")]
    [InlineData(RefundAction.Reject, "Rejected")]
    public async Task Decide_SingleApproval_WritesStatusAndOneAuditRow(RefundAction action, string expectedStatus)
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var at = Utc();

        var result = await Store(schema.DataSource).DecideAsync(Command(id, "acme", action, "jane.doe@acme.test", "acme-key-1", at), Ct);

        var decided = Assert.IsType<RefundDecisionResult.Decided>(result).Request;
        Assert.Equal((expectedStatus, "jane.doe@acme.test"), (decided.Status.ToString(), decided.DecidedBy));
        Assert.Equal((expectedStatus, "jane.doe@acme.test"), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal(
            new Decision(
                "acme", id, action.ToString(), "jane.doe@acme.test", "acme-key-1", at, 450.00m, "USD", expectedStatus,
                action == RefundAction.Approve ? 450.00m : null),
            Assert.Single(await ReadDecisionsAsync(schema.DataSource)));
    }

    [Fact]
    public async Task Decide_TwoApprovals_AuditsEveryAppliedDecisionOnly()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var small = await InsertAsync(schema.DataSource, "acme", ticket, "ord-2", "Pending", Utc(), amount: 50m);
        var store = Store(schema.DataSource, threshold: 100m);
        var start = Utc();

        var first = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane", start), Ct);
        var same = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane", start.AddMinutes(1)), Ct);
        var notFound = await store.DecideAsync(Command(id, "globex", RefundAction.Approve, "greta", "key-greta", start.AddMinutes(2)), Ct);
        var second = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john", "key-john", start.AddMinutes(3)), Ct);
        var late = await store.DecideAsync(Command(id, "acme", RefundAction.Reject, "jane", "key-jane", start.AddMinutes(4)), Ct);
        var smallApproved = await store.DecideAsync(Command(small, "acme", RefundAction.Approve, "jane", "key-jane", start.AddMinutes(5)), Ct);

        var pending = Assert.IsType<RefundDecisionResult.Decided>(first).Request;
        Assert.Equal((RefundRequestStatus.Pending, null, null), (pending.Status, pending.DecidedBy, pending.DecidedAt));
        Assert.Equal(["jane"], pending.ApprovedBy);
        Assert.IsType<RefundDecisionResult.SameApprover>(same);
        Assert.IsType<RefundDecisionResult.NotFound>(notFound);
        var approved = Assert.IsType<RefundDecisionResult.Decided>(second).Request;
        Assert.Equal((RefundRequestStatus.Approved, "john", start.AddMinutes(3)), (approved.Status, approved.DecidedBy, approved.DecidedAt));
        Assert.Equal(["jane", "john"], approved.ApprovedBy);
        Assert.Equal(RefundRequestStatus.Approved, Assert.IsType<RefundDecisionResult.AlreadyDecided>(late).Current);
        Assert.Equal(RefundRequestStatus.Approved, Assert.IsType<RefundDecisionResult.Decided>(smallApproved).Request.Status);
        Assert.Equal(("Approved", "john"), await ReadRequestAsync(schema.DataSource, id));

        Assert.Equal(
            [
                new Decision("acme", id, "Approve", "jane", "key-jane", start, 450.00m, "USD", "Pending", 450.00m),
                new Decision("acme", id, "Approve", "john", "key-john", start.AddMinutes(3), 450.00m, "USD", "Approved", 450.00m),
                new Decision("acme", small, "Approve", "jane", "key-jane", start.AddMinutes(5), 50.00m, "USD", "Approved", 50.00m),
            ],
            await ReadDecisionsAsync(schema.DataSource));
    }

    [Fact]
    public async Task Decide_RejectAfterFirstApproval_Rejects()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = Store(schema.DataSource, threshold: 100m);
        var start = Utc();

        await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane", start), Ct);
        var rejected = await store.DecideAsync(Command(id, "acme", RefundAction.Reject, "jane", "key-jane", start.AddMinutes(1)), Ct);
        var approve = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john", "key-john", start.AddMinutes(2)), Ct);

        var request = Assert.IsType<RefundDecisionResult.Decided>(rejected).Request;
        Assert.Equal((RefundRequestStatus.Rejected, "jane"), (request.Status, request.DecidedBy));
        Assert.Equal(RefundRequestStatus.Rejected, Assert.IsType<RefundDecisionResult.AlreadyDecided>(approve).Current);
        Assert.Equal(["Pending", "Rejected"], (await ReadDecisionsAsync(schema.DataSource)).Select(decision => decision.ResultingStatus));
    }

    [Fact]
    public async Task AuditLog_IsAppendOnly()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        await Store(schema.DataSource).DecideAsync(Command(id, "acme", RefundAction.Approve, "jane"), Ct);
        var before = await ReadDecisionsAsync(schema.DataSource);

        foreach (var sql in new[]
        {
            "UPDATE refund_decisions SET approver = 'mallory'",
            "UPDATE refund_decisions SET resulting_status = 'Rejected' WHERE approver = 'jane'",
            "DELETE FROM refund_decisions",
            "TRUNCATE refund_decisions",
        })
        {
            await using var command = schema.DataSource.CreateCommand(sql);
            var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            Assert.Contains("append-only", error.MessageText, StringComparison.Ordinal);
        }

        Assert.Equal(before, await ReadDecisionsAsync(schema.DataSource));
        Assert.Single(before);
    }

    [Fact]
    public async Task Decide_ConcurrentFinalApprovals_ExactlyOneApproves()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var store = Store(schema.DataSource, threshold: 100m);

        for (var round = 0; round < 5; round++)
        {
            var id = await InsertAsync(schema.DataSource, "acme", ticket, $"ord-final-{round}", "Pending", Utc());
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane"), Ct);

            var results = await Task.WhenAll(new[] { "john", "jill" }.Select(approver =>
                Task.Run(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, approver, $"key-{approver}"), Ct), Ct)));

            Assert.Single(results, result => result is RefundDecisionResult.Decided { Request.Status: RefundRequestStatus.Approved });
            Assert.Single(results, result => result is RefundDecisionResult.AlreadyDecided { Current: RefundRequestStatus.Approved });
            var decisions = (await ReadDecisionsAsync(schema.DataSource)).Where(decision => decision.RequestId == id).ToArray();
            Assert.Equal(["Pending", "Approved"], decisions.Select(decision => decision.ResultingStatus));
        }
    }

    [Fact]
    public async Task Decide_ConcurrentFirstApprovals_OneFirstAndOneFinal()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var store = Store(schema.DataSource, threshold: 100m);

        for (var round = 0; round < 5; round++)
        {
            var id = await InsertAsync(schema.DataSource, "acme", ticket, $"ord-first-{round}", "Pending", Utc());

            var results = await Task.WhenAll(new[] { "jane", "john" }.Select(approver =>
                Task.Run(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, approver, $"key-{approver}"), Ct), Ct)));

            Assert.Single(results, result => result is RefundDecisionResult.Decided { Request.Status: RefundRequestStatus.Pending });
            Assert.Single(results, result => result is RefundDecisionResult.Decided { Request.Status: RefundRequestStatus.Approved });
            // Each task took its timestamp before it got the row lock, so decided_at order need not match apply order.
            var decisions = (await ReadDecisionsAsync(schema.DataSource)).Where(decision => decision.RequestId == id).ToArray();
            Assert.Equal(["Approved", "Pending"], decisions.Select(decision => decision.ResultingStatus).Order());
            Assert.Equal(["jane", "john"], decisions.Select(decision => decision.Approver).Order());
        }

        // The same approver twice at once: one approval, one SameApprover, never two rows from one approver.
        var sameId = await InsertAsync(schema.DataSource, "acme", ticket, "ord-same", "Pending", Utc());
        var same = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Task.Run(() => store.DecideAsync(Command(sameId, "acme", RefundAction.Approve, "jane", "key-jane"), Ct), Ct)));
        Assert.Single(same, result => result is RefundDecisionResult.Decided { Request.Status: RefundRequestStatus.Pending });
        Assert.Single(same, result => result is RefundDecisionResult.SameApprover);
        Assert.Single(await ReadDecisionsAsync(schema.DataSource), decision => decision.RequestId == sameId);
    }

    [Fact]
    public async Task Decide_CancelledBeforeCommit_WritesNothing()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = Store(schema.DataSource);

        // Another transaction blocks inserts into the audit table, so the decision stalls after its UPDATE.
        await using (var blocker = await schema.DataSource.OpenConnectionAsync(Ct))
        await using (var blockerTransaction = await blocker.BeginTransactionAsync(Ct))
        {
            await using (var lockTable = new NpgsqlCommand("LOCK TABLE refund_decisions IN EXCLUSIVE MODE", blocker, blockerTransaction))
            {
                await lockTable.ExecuteNonQueryAsync(Ct);
            }

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cancel.CancelAfter(TimeSpan.FromMilliseconds(500));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.DecideAsync(Command(id, "acme", RefundAction.Reject, "jane"), cancel.Token));

            await blockerTransaction.RollbackAsync(Ct);
        }

        Assert.Equal(("Pending", (string?)null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Empty(await ReadDecisionsAsync(schema.DataSource));

        // Once the lock is gone the same decision goes through.
        Assert.IsType<RefundDecisionResult.Decided>(await store.DecideAsync(Command(id, "acme", RefundAction.Reject, "jane"), Ct));
        Assert.Single(await ReadDecisionsAsync(schema.DataSource));
    }

    [Fact]
    public async Task Decide_TwoConcurrentApprovals_ExactlyOneSucceeds()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = Store(schema.DataSource);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, $"approver-{i}", $"key-{i}"), Ct), Ct)));

        Assert.Single(results, result => result is RefundDecisionResult.Decided);
        Assert.Equal(7, results.Count(result => result is RefundDecisionResult.AlreadyDecided { Current: RefundRequestStatus.Approved }));
        Assert.Single(await ReadDecisionsAsync(schema.DataSource));
    }

    [Fact]
    public async Task Decide_PartialApproval_StoresApprovedAmount()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = Store(schema.DataSource);
        var at = Utc();

        var result = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane", at, 225.00m), Ct);

        var decided = Assert.IsType<RefundDecisionResult.Decided>(result).Request;
        Assert.Equal((RefundRequestStatus.Approved, 450.00m, 225.00m), (decided.Status, decided.Amount, decided.ApprovedAmount));
        Assert.Equal(225.00m, await ReadApprovedAmountAsync(schema.DataSource, id));
        // amount stays the proposed amount; approved_amount is what this approval approved.
        Assert.Equal(
            new Decision("acme", id, "Approve", "jane", "key-jane", at, 450.00m, "USD", "Approved", 225.00m),
            Assert.Single(await ReadDecisionsAsync(schema.DataSource)));
    }

    [Fact]
    public async Task Decide_AmountAboveProposed_WritesNothing()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = Store(schema.DataSource);

        var tooHigh = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", amount: 450.01m), Ct);
        // An unknown id or another tenant's is still not found, whatever the amount.
        var otherTenant = await store.DecideAsync(Command(id, "globex", RefundAction.Approve, "greta", amount: 9999m), Ct);

        Assert.IsType<RefundDecisionResult.AmountTooHigh>(tooHigh);
        Assert.IsType<RefundDecisionResult.NotFound>(otherTenant);
        Assert.Equal(("Pending", (string?)null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Null(await ReadApprovedAmountAsync(schema.DataSource, id));
        Assert.Empty(await ReadDecisionsAsync(schema.DataSource));
    }

    [Fact]
    public async Task Decide_TwoApprovers_MustApproveTheFirstApprovalsAmount()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        // Above the threshold: two approvers, and approving 300.00 of it does not lower that.
        var store = Store(schema.DataSource, threshold: 400m);
        var start = Utc();

        var first = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane", start, 300.00m), Ct)).Request;

        Assert.Equal((RefundRequestStatus.Pending, 300.00m), (first.Status, first.ApprovedAmount));
        var listed = Assert.Single(await store.ListPendingAsync("acme", 100, Ct));
        Assert.Equal((450.00m, 300.00m), (listed.Amount, listed.ApprovedAmount));
        Assert.Null(await ReadApprovedAmountAsync(schema.DataSource, id));

        // Another amount, or none (the full amount), writes nothing.
        Assert.IsType<RefundDecisionResult.AmountDiffers>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john", "key-john", start.AddMinutes(1), 250.00m), Ct));
        Assert.IsType<RefundDecisionResult.AmountDiffers>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john", "key-john", start.AddMinutes(2)), Ct));
        Assert.Single(await ReadDecisionsAsync(schema.DataSource));
        Assert.Equal(("Pending", (string?)null), await ReadRequestAsync(schema.DataSource, id));

        var approved = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john", "key-john", start.AddMinutes(3), 300.00m), Ct)).Request;

        Assert.Equal((RefundRequestStatus.Approved, 300.00m), (approved.Status, approved.ApprovedAmount));
        Assert.Equal(300.00m, await ReadApprovedAmountAsync(schema.DataSource, id));
        Assert.Equal(
            [
                new Decision("acme", id, "Approve", "jane", "key-jane", start, 450.00m, "USD", "Pending", 300.00m),
                new Decision("acme", id, "Approve", "john", "key-john", start.AddMinutes(3), 450.00m, "USD", "Approved", 300.00m),
            ],
            await ReadDecisionsAsync(schema.DataSource));
    }

    [Fact]
    public async Task Decide_RejectAfterPartialApproval_LeavesApprovedAmountNull()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = Store(schema.DataSource, threshold: 100m);
        var start = Utc();

        await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane", start, 300.00m), Ct);
        var rejected = await store.DecideAsync(Command(id, "acme", RefundAction.Reject, "john", "key-john", start.AddMinutes(1)), Ct);

        Assert.Equal(RefundRequestStatus.Rejected, Assert.IsType<RefundDecisionResult.Decided>(rejected).Request.Status);
        Assert.Null(await ReadApprovedAmountAsync(schema.DataSource, id));
        Assert.Equal([300.00m, null], (await ReadDecisionsAsync(schema.DataSource)).Select(decision => decision.ApprovedAmount));
    }

    [Fact]
    public async Task Decide_LegacyApproveRowWithoutAmount_IsReadAsTheFullAmount()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        // A first approval written before migration 0010, without approved_amount.
        await MigrateAsync(schema.DataSource, MigrationCatalog.Embedded.Take(9).ToArray());
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = Guid.CreateVersion7();
        var start = Utc();
        await using (var legacy = schema.DataSource.CreateCommand($"""
            INSERT INTO refund_requests
                (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, kind)
            VALUES ('{id}', 'acme', '{ticket}', 'usr-1001', 'ord-1', ARRAY['pay-1'], 450.00, 'USD', 'r', 'Pending', now(), 'refund');
            INSERT INTO refund_decisions
                (id, tenant_id, refund_request_id, action, approver, key_name, decided_at, amount, currency, resulting_status)
            VALUES ('{Guid.CreateVersion7()}', 'acme', '{id}', 'Approve', 'jane', 'key-jane', now(), 450.00, 'USD', 'Pending');
            """))
        {
            await legacy.ExecuteNonQueryAsync(Ct);
        }

        Assert.Equal([10, 11, 12, 13], (await MigrateAsync(schema.DataSource)).Select(migration => migration.Version));
        var store = Store(schema.DataSource, threshold: 100m);

        Assert.Equal(450.00m, Assert.Single(await store.ListPendingAsync("acme", 100, Ct)).ApprovedAmount);
        Assert.IsType<RefundDecisionResult.AmountDiffers>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john", "key-john", start, 225.00m), Ct));
        var approved = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john", "key-john", start.AddMinutes(1)), Ct)).Request;

        Assert.Equal((RefundRequestStatus.Approved, 450.00m), (approved.Status, approved.ApprovedAmount));
        Assert.Equal(450.00m, await ReadApprovedAmountAsync(schema.DataSource, id));
        Assert.Equal([null, 450.00m], (await ReadDecisionsAsync(schema.DataSource)).Select(decision => decision.ApprovedAmount));
    }

    [Fact]
    public async Task Decide_ApprovalAboveTheRemainingAmount_WritesNothing()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var balances = new FakeRefundBalanceReader().Set("ord-1", new RefundBalance(225.00m, 225.00m));
        var store = Store(schema.DataSource, balances: balances);

        var full = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane"), Ct);
        var above = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", amount: 225.01m), Ct);

        Assert.Equal(225.00m, Assert.IsType<RefundDecisionResult.AmountExceedsRemaining>(full).RemainingAmount);
        Assert.IsType<RefundDecisionResult.AmountExceedsRemaining>(above);
        Assert.Equal(("Pending", (string?)null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Empty(await ReadDecisionsAsync(schema.DataSource));
        Assert.All(balances.Calls, call => Assert.Equal(("acme", id), call));

        var exact = await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", amount: 225.00m), Ct);

        Assert.Equal(
            (RefundRequestStatus.Approved, 225.00m),
            (Assert.IsType<RefundDecisionResult.Decided>(exact).Request.Status, await ReadApprovedAmountAsync(schema.DataSource, id)));
    }

    [Fact]
    public async Task Decide_BalanceUnknownOrReadFails_ApprovalWritesNothingRejectWorks()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var balances = new FakeRefundBalanceReader().Set("ord-1", null);
        var store = Store(schema.DataSource, balances: balances);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane"), Ct));
        balances.ExceptionToThrow = new TimeoutException("backend");
        await Assert.ThrowsAsync<TimeoutException>(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane"), Ct));

        Assert.Equal(("Pending", (string?)null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Empty(await ReadDecisionsAsync(schema.DataSource));

        var rejected = await store.DecideAsync(Command(id, "acme", RefundAction.Reject, "jane"), Ct);
        Assert.Equal(RefundRequestStatus.Rejected, Assert.IsType<RefundDecisionResult.Decided>(rejected).Request.Status);
        // A decided request is AlreadyDecided without reading the balance.
        Assert.IsType<RefundDecisionResult.AlreadyDecided>(await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john"), Ct));
        Assert.Equal(2, balances.Calls.Count);
    }

    [Fact]
    public async Task Decide_AmountWithTrailingZeros_IsStoredWithTwoDecimals()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());

        var result = await Store(schema.DataSource).DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", amount: 225.000m), Ct);

        Assert.IsType<RefundDecisionResult.Decided>(result);
        var stored = await ReadApprovedAmountAsync(schema.DataSource, id);
        Assert.Equal("225.00", stored?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(
            "225.00",
            Assert.Single(await ReadDecisionsAsync(schema.DataSource)).ApprovedAmount?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Decisions_OfAnotherTenantWithTheSameRequestId_AreNotRead()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        // A stray decision row of another tenant that names acme's request id.
        await using (var stray = schema.DataSource.CreateCommand($"""
            INSERT INTO refund_decisions
                (id, tenant_id, refund_request_id, action, approver, key_name, decided_at, amount, currency, resulting_status,
                 approved_amount)
            VALUES ('{Guid.CreateVersion7()}', 'globex', '{id}', 'Approve', 'mallory', 'key-mallory', now(), 450.00, 'USD',
                'Pending', 100.00)
            """))
        {
            await stray.ExecuteNonQueryAsync(Ct);
        }

        var store = Store(schema.DataSource, threshold: 100m);

        var listed = Assert.Single(await store.ListPendingAsync("acme", 100, Ct));
        Assert.Empty(listed.ApprovedBy);
        Assert.Null(listed.ApprovedAmount);

        // Read with the stray row, jane's full approval would differ from 100.00, or complete the two approvals.
        var first = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane"), Ct)).Request;

        Assert.Equal((RefundRequestStatus.Pending, 450.00m), (first.Status, first.ApprovedAmount));
        Assert.Equal(["jane"], first.ApprovedBy);
        Assert.Equal(["jane"], Assert.Single(await store.ListPendingAsync("acme", 100, Ct)).ApprovedBy);
    }

    [Fact]
    public async Task Decide_SplitOrder_RemainderStillNeedsTwoApprovers()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        // 200.00 of the 450.00 order was executed; the 250.00 remainder is below the 300 threshold on its own.
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "Executed", 200.00m);
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc(), amount: 250.00m);
        var balances = new FakeRefundBalanceReader().Set("ord-1", new RefundBalance(200.00m, 250.00m));
        var store = Store(schema.DataSource, threshold: 300m, balances: balances);
        var start = Utc();

        var listed = Assert.Single(await store.ListPendingAsync("acme", 100, Ct));
        Assert.Equal((200.00m, 0m), (listed.OrderExecutedAmount, listed.OrderReservedAmount));

        var first = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane", start), Ct)).Request;
        Assert.Equal((RefundRequestStatus.Pending, 200.00m), (first.Status, first.OrderExecutedAmount));
        Assert.Equal(("Pending", (string?)null), await ReadRequestAsync(schema.DataSource, id));

        var second = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john", "key-john", start.AddMinutes(1)), Ct)).Request;
        Assert.Equal(RefundRequestStatus.Approved, second.Status);
        Assert.Equal(["Pending", "Approved"], (await ReadDecisionsAsync(schema.DataSource)).Select(decision => decision.ResultingStatus));
    }

    [Fact]
    public async Task Decide_OrderTotalBelowTheThreshold_OneApprovalApproves()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var globexTicket = await AddTicketAsync(schema.DataSource, "globex");
        // Executed 100.00 + this 150.00 = 250.00, at most the 300 threshold. Not counted: Failed and Rejected requests,
        // another order, another currency and another tenant.
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "Executed", 100.00m);
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "Failed", 300.00m);
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "Rejected", null);
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-2", "Executed", 450.00m);
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "Executed", 450.00m, currency: "EUR");
        await InsertOrderRequestAsync(schema.DataSource, "globex", globexTicket, "ord-1", "Executed", 450.00m);
        var remainder = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc(), amount: 150.00m);
        // A first request of another order, below the threshold.
        var first = await InsertAsync(schema.DataSource, "acme", ticket, "ord-3", "Pending", Utc(), amount: 250.00m);
        var store = Store(schema.DataSource, threshold: 300m);

        foreach (var id in new[] { remainder, first })
        {
            var decided = Assert.IsType<RefundDecisionResult.Decided>(
                await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane"), Ct)).Request;
            Assert.Equal(RefundRequestStatus.Approved, decided.Status);
        }
    }

    [Fact]
    public async Task Decide_DeadLetteredRequest_CountsTowardTheThresholdNotTheCap()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        // 200.00 of the 450.00 order dead-lettered after the backend refunded it: the outcome is unknown, so it counts
        // toward the order total (200.00 + 250.00 is above the 300 threshold), but it reserves nothing.
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "DeadLettered", 200.00m);
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc(), amount: 250.00m);
        var balances = new FakeRefundBalanceReader().Set("ord-1", new RefundBalance(200.00m, 250.00m));
        var store = Store(schema.DataSource, threshold: 300m, balances: balances);
        var start = Utc();

        var listed = Assert.Single(await store.ListPendingAsync("acme", 100, Ct));
        Assert.Equal((200.00m, 0m), (listed.OrderExecutedAmount, listed.OrderReservedAmount));

        // The full 250.00 is within the cap; the first approval alone does not approve.
        var first = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", "key-jane", start), Ct)).Request;
        Assert.Equal((RefundRequestStatus.Pending, 250.00m), (first.Status, first.ApprovedAmount));
        Assert.Equal(("Pending", (string?)null), await ReadRequestAsync(schema.DataSource, id));

        var second = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "john", "key-john", start.AddMinutes(1)), Ct)).Request;
        Assert.Equal((RefundRequestStatus.Approved, 250.00m), (second.Status, second.ApprovedAmount));
        Assert.Equal(["Pending", "Approved"], (await ReadDecisionsAsync(schema.DataSource)).Select(decision => decision.ResultingStatus));
    }

    [Fact]
    public async Task Decide_DeadLetteredOfAnotherTenantOrderOrCurrency_DoesNotCount()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var globexTicket = await AddTicketAsync(schema.DataSource, "globex");
        await InsertOrderRequestAsync(schema.DataSource, "globex", globexTicket, "ord-1", "DeadLettered", 450.00m);
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-2", "DeadLettered", 450.00m);
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "DeadLettered", 450.00m, currency: "EUR");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc(), amount: 250.00m);
        var store = Store(schema.DataSource, threshold: 300m);

        var listed = Assert.Single(await store.ListPendingAsync("acme", 100, Ct));
        Assert.Equal((0m, 0m), (listed.OrderExecutedAmount, listed.OrderReservedAmount));

        var decided = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane"), Ct)).Request;
        Assert.Equal(RefundRequestStatus.Approved, decided.Status);
    }

    [Fact]
    public async Task Decide_AmountReservedByAnApprovedRequest_CapsTheApproval()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        // Approved, not executed yet: the marketplace (the default fake) still shows the whole 450.00 refundable.
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "Approved", 300.00m);
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = Store(schema.DataSource);

        var listed = Assert.Single(await store.ListPendingAsync("acme", 100, Ct));
        Assert.Equal((0m, 300.00m), (listed.OrderExecutedAmount, listed.OrderReservedAmount));

        Assert.Equal(
            150.00m,
            Assert.IsType<RefundDecisionResult.AmountExceedsRemaining>(
                await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane"), Ct)).RemainingAmount);
        Assert.IsType<RefundDecisionResult.AmountExceedsRemaining>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", amount: 150.01m), Ct));
        Assert.Empty(await ReadDecisionsAsync(schema.DataSource));
        Assert.Equal(("Pending", (string?)null), await ReadRequestAsync(schema.DataSource, id));

        var rest = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", amount: 150.00m), Ct)).Request;
        Assert.Equal((RefundRequestStatus.Approved, 150.00m, 300.00m), (rest.Status, rest.ApprovedAmount, rest.OrderReservedAmount));
    }

    [Fact]
    public async Task Decide_FreedOrForeignReservations_DoNotCount()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var globexTicket = await AddTicketAsync(schema.DataSource, "globex");
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "Failed", 300.00m);
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "DeadLettered", 300.00m);
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-1", "Rejected", null);
        await InsertOrderRequestAsync(schema.DataSource, "acme", ticket, "ord-2", "Approved", 450.00m);
        await InsertOrderRequestAsync(schema.DataSource, "globex", globexTicket, "ord-1", "Approved", 450.00m);
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "ord-1", "Pending", Utc());
        var store = Store(schema.DataSource);

        Assert.Equal(0m, Assert.Single(await store.ListPendingAsync("acme", 100, Ct)).OrderReservedAmount);
        var approved = Assert.IsType<RefundDecisionResult.Decided>(
            await store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane"), Ct)).Request;

        Assert.Equal((RefundRequestStatus.Approved, 450.00m), (approved.Status, approved.ApprovedAmount));
    }

    private static async Task InsertOrderRequestAsync(
        NpgsqlDataSource dataSource, string tenantId, Guid ticketId, string orderId, string status, decimal? approvedAmount,
        string currency = "USD")
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO refund_requests
                (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, kind,
                 decided_at, decided_by, approved_amount, executed_at, failure_reason)
            VALUES ($1, $2, $3, 'usr-1001', $4, ARRAY['pay-1'], 450.00, $7, 'earlier', $5, now(), 'refund',
                now(), 'jane', $6,
                CASE WHEN $5 IN ('Executed', 'Failed', 'DeadLettered') THEN now() END,
                CASE WHEN $5 = 'Failed' THEN 'amount_mismatch' END)
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7() });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = orderId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = status });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)approvedAmount ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Numeric });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = currency });
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<decimal?> ReadApprovedAmountAsync(NpgsqlDataSource dataSource, Guid id)
    {
        await using var command = dataSource.CreateCommand("SELECT approved_amount FROM refund_requests WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return await command.ExecuteScalarAsync(Ct) is decimal value ? value : null;
    }

    [Fact]
    public async Task GetTicket_ReturnsOwnTenantsTicketOnly()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var start = Utc();
        var ticket = new Ticket(Guid.CreateVersion7(), "acme", "usr-1001", "Refund ✓", "Line one\n<script>alert(1)</script>", TicketStatus.Pending, start);
        await new PostgresTicketStore(schema.DataSource).AddAsync(ticket, Ct);
        var otherTicket = await AddTicketAsync(schema.DataSource, "globex");
        var own = await InsertAsync(schema.DataSource, "acme", ticket.Id, "ord-1", "Pending", Utc());
        var decided = await InsertAsync(schema.DataSource, "acme", ticket.Id, "ord-2", "Rejected", Utc(), decidedAt: Utc(), decidedBy: "jane");
        var globex = await InsertAsync(schema.DataSource, "globex", otherTicket, "ord-1", "Pending", Utc());
        // A corrupt row: acme's request names globex's ticket. It must never show that ticket.
        var crossed = await InsertAsync(schema.DataSource, "acme", otherTicket, "ord-3", "Pending", Utc());
        var store = Store(schema.DataSource);

        var read = await store.GetTicketAsync(own, "acme", Ct);

        Assert.Equal(new RefundTicketView(ticket.Id, "usr-1001", "Refund ✓", "Line one\n<script>alert(1)</script>", start), read);
        Assert.Equal(ticket.Id, (await store.GetTicketAsync(decided, "acme", Ct))?.TicketId);
        Assert.Null(await store.GetTicketAsync(globex, "acme", Ct));
        Assert.Null(await store.GetTicketAsync(own, "globex", Ct));
        Assert.Null(await store.GetTicketAsync(crossed, "acme", Ct));
        Assert.Null(await store.GetTicketAsync(Guid.CreateVersion7(), "acme", Ct));
        Assert.Equal(otherTicket, (await store.GetTicketAsync(globex, "globex", Ct))?.TicketId);
    }

    [Fact]
    public async Task Decide_InvalidCommand_ThrowsArgumentException()
    {
        // No database needed: the command is checked before any connection opens.
        await using var dataSource = NpgsqlDataSource.Create(DefaultPostgres);
        var store = Store(dataSource);
        var id = Guid.CreateVersion7();

        await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(Command(id, "acme", (RefundAction)42, "jane"), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, " "), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", ""), Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.DecideAsync(null!, Ct));
        // An amount on a reject, an amount of zero or less, or one with more than two decimal places.
        await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(Command(id, "acme", RefundAction.Reject, "jane", amount: 100m), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", amount: 0m), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", amount: -1m), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(Command(id, "acme", RefundAction.Approve, "jane", amount: 225.001m), Ct));
    }

    // Without a balance reader, nothing of an order has been refunded yet.
    private static PostgresRefundRequestStore Store(
        NpgsqlDataSource dataSource, decimal? threshold = null, IRefundBalanceReader? balances = null) =>
        new(dataSource, new RefundApprovalPolicy(Options.Create(new RefundOptions
        {
            SecondApprovalThresholds = threshold is { } amount ? new() { ["acme"] = new() { ["USD"] = amount } } : new(),
        })), balances ?? new FakeRefundBalanceReader());

    private static RefundDecisionCommand Command(
        Guid id, string tenantId, RefundAction action, string approver, string keyName = "approver-key", DateTimeOffset? at = null,
        decimal? amount = null) =>
        new(id, tenantId, action, approver, keyName, at ?? Utc(), amount);

    private sealed record Decision(
        string TenantId, Guid RequestId, string Action, string Approver, string KeyName, DateTimeOffset DecidedAt,
        decimal Amount, string Currency, string ResultingStatus, decimal? ApprovedAmount);

    private static async Task<List<Decision>> ReadDecisionsAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT tenant_id, refund_request_id, action, approver, key_name, decided_at, amount, currency, resulting_status,
                approved_amount
            FROM refund_decisions
            ORDER BY decided_at, id
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var decisions = new List<Decision>();
        while (await reader.ReadAsync(Ct))
        {
            decisions.Add(new Decision(
                reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5), reader.GetDecimal(6), reader.GetString(7), reader.GetString(8),
                await reader.IsDBNullAsync(9, Ct) ? null : reader.GetDecimal(9)));
        }

        return decisions;
    }

    private static async Task<(string Status, string? DecidedBy)> ReadRequestAsync(NpgsqlDataSource dataSource, Guid id)
    {
        await using var command = dataSource.CreateCommand("SELECT status, decided_by FROM refund_requests WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (reader.GetString(0), await reader.IsDBNullAsync(1, Ct) ? null : reader.GetString(1));
    }

    private static Task<IReadOnlyList<Migration>> MigrateAsync(NpgsqlDataSource dataSource, IReadOnlyList<Migration>? migrations = null) =>
        new PostgresMigrationRunner(dataSource, migrations ?? MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
            .MigrateAsync(Ct);

    private static void SkipUnlessOptedIn() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", SkipReason);

    // PostgreSQL stores microseconds: truncate so read-backs compare equal.
    private static DateTimeOffset Utc()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Ticks - now.Ticks % 10, TimeSpan.Zero);
    }

    private static async Task<Guid> AddTicketAsync(NpgsqlDataSource dataSource, string tenantId)
    {
        var ticket = new Ticket(Guid.CreateVersion7(), tenantId, "usr-1001", "Refund please", "The logo is wrong.", TicketStatus.Pending, Utc());
        await new PostgresTicketStore(dataSource).AddAsync(ticket, Ct);
        return ticket.Id;
    }

    private static async Task<Guid> InsertAsync(
        NpgsqlDataSource dataSource,
        string tenantId,
        Guid ticketId,
        string orderId,
        string status,
        DateTimeOffset createdAt,
        decimal amount = 450.00m,
        string currency = "USD",
        DateTimeOffset? decidedAt = null,
        string? decidedBy = null,
        string kind = "refund",
        decimal? approvedAmount = null)
    {
        var id = Guid.CreateVersion7();
        // An approved row (Approved and later) has an approved amount: the full amount unless given.
        approvedAmount ??= status is "Approved" or "Executed" or "Failed" or "DeadLettered" ? amount : null;
        await using var command = dataSource.CreateCommand("""
            INSERT INTO refund_requests
                (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at, decided_at, decided_by, kind,
                 approved_amount)
            VALUES ($1, $2, $3, 'usr-1001', $4, ARRAY['pay-1', 'pay-2'], $5, $6, 'Wrong logo ✓', $7, $8, $9, $10, $11, $12)
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = orderId });
        command.Parameters.Add(new NpgsqlParameter<decimal> { TypedValue = amount });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = currency });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = status });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = createdAt });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)decidedAt ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)decidedBy ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = kind });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)approvedAmount ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Numeric });
        await command.ExecuteNonQueryAsync(Ct);
        return id;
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
            var name = $"refund_test_{Guid.NewGuid():N}";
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
