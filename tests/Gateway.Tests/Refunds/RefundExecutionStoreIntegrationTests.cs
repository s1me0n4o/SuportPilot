using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using SupportPilot.Database;
using SupportPilot.Gateway.Refunds.Execution;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Shared.Refunds;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Refunds;

/// <summary>
/// Opt-in tests of <see cref="PostgresRefundExecutionStore"/> and migrations 0006 and 0007 against the real PostgreSQL
/// from infra/docker-compose.yml, like <c>RefundRequestStoreIntegrationTests</c>: run with
/// SUPPORTPILOT_INTEGRATION_TESTS=1, override the connection string with ConnectionStrings__Postgres. Each test works in
/// a temporary schema that it drops afterwards.
/// </summary>
public class RefundExecutionStoreIntegrationTests
{
    private const string OptInVariable = "SUPPORTPILOT_INTEGRATION_TESTS";
    private const string SkipReason = "Integration tests run only with " + OptInVariable + "=1 and infra/docker-compose.yml up.";
    private const string DefaultPostgres = "Host=localhost;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot";
    private const string Answer = "Your refund of 450.00 USD for order ord-1001 has been issued.";

    private static readonly RefundRetryPolicy Policy = new(MaxAttempts: 3, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migration_ExecutedFailedAndDeadLetteredNeedExecutedAtAndKnownFailureReason()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var decided = Utc();

        // Accepted: Executed, Failed (with a known code) and DeadLettered with executed_at, Approved with neither.
        await InsertAsync(schema.DataSource, "acme", ticket, "Executed", decided, executedAt: Utc());
        await InsertAsync(schema.DataSource, "acme", ticket, "Failed", decided, executedAt: Utc(), failureReason: "payment_not_refundable");
        foreach (var code in RefundFailureCodes.All)
        {
            await InsertAsync(schema.DataSource, "acme", ticket, "Failed", decided, executedAt: Utc(), failureReason: code);
        }

        await InsertAsync(schema.DataSource, "acme", ticket, "DeadLettered", decided, executedAt: Utc(), attemptCount: 5);
        await InsertAsync(schema.DataSource, "acme", ticket, "Approved", decided);
        await InsertAsync(schema.DataSource, "acme", ticket, "Approved", decided, attemptCount: 2, lastAttemptAt: Utc(), nextAttemptAt: Utc());

        // Rejected: every other combination.
        (string Status, bool ExecutedAt, string? FailureReason)[] invalid =
        [
            ("Executed", false, null),
            ("Failed", false, "payment_not_refundable"),
            ("Failed", true, null),
            ("Failed", true, "bogus_code"),
            ("Failed", true, "Payment_Not_Refundable"),
            ("Executed", true, "payment_not_refundable"),
            ("Approved", true, null),
            ("Approved", false, "payment_not_refundable"),
            ("Rejected", true, null),
            ("DeadLettered", false, null),
            ("DeadLettered", true, "payment_not_refundable"),
            ("deadlettered", true, null),
            ("Done", true, null),
        ];
        foreach (var (status, executedAt, failureReason) in invalid)
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(
                schema.DataSource, "acme", ticket, status, decided, executedAt: executedAt ? Utc() : null, failureReason: failureReason));
            Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
        }

        // attempt_count is never negative.
        var negative = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(
            schema.DataSource, "acme", ticket, "Approved", decided, attemptCount: -1));
        Assert.Equal(PostgresErrorCodes.CheckViolation, negative.SqlState);

        // An executed row keeps its decision: decided_at and decided_by are still required.
        var undecided = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(
            schema.DataSource, "acme", ticket, "DeadLettered", decided: null, executedAt: Utc()));
        Assert.Equal(PostgresErrorCodes.CheckViolation, undecided.SqlState);

        // Re-running the migration's SQL keeps every constraint working.
        await ExecuteAsync(schema.DataSource, MigrationCatalog.Embedded[6].Sql);
        await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(schema.DataSource, "acme", ticket, "DeadLettered", decided));
        await InsertAsync(schema.DataSource, "acme", ticket, "DeadLettered", decided, executedAt: Utc());
    }

    [Fact]
    public async Task Migration_RowsValidUnder0006StayValid()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource, MigrationCatalog.Embedded.Take(6).ToList());
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var ids = new List<Guid>
        {
            await InsertAsync(schema.DataSource, "acme", ticket, "Pending", decided: null, legacy: true),
            await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc(), legacy: true),
            await InsertAsync(schema.DataSource, "acme", ticket, "Rejected", Utc(), legacy: true),
            await InsertAsync(schema.DataSource, "acme", ticket, "Executed", Utc(), executedAt: Utc(), legacy: true),
            await InsertAsync(schema.DataSource, "acme", ticket, "Failed", Utc(), executedAt: Utc(), failureReason: "not_client", legacy: true),
        };

        Assert.Equal([7, 8, 9, 10, 11, 12, 13], (await MigrateAsync(schema.DataSource)).Select(migration => migration.Version));

        foreach (var id in ids)
        {
            Assert.Equal((0, null, null), await ReadAttemptsAsync(schema.DataSource, id));
        }

        // 0009 backfilled every existing row as a held-funds refund.
        await using (var kinds = schema.DataSource.CreateCommand("SELECT DISTINCT kind FROM refund_requests"))
        {
            Assert.Equal("refund", await kinds.ExecuteScalarAsync(Ct));
        }

        // The existing Approved request is due and listed.
        Assert.Equal([ids[1]], (await new PostgresRefundExecutionStore(schema.DataSource).ListDueAsync(Utc(), 10, Ct)).Select(key => key.Id));
    }

    [Fact]
    public async Task Migration_RefundExecutionsIsAppendOnlyAndConsistent()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var request = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());

        // Accepted: the consistent combinations.
        var row = await InsertExecutionAsync(schema.DataSource, request, "Executed", "refunded", null);
        await InsertExecutionAsync(schema.DataSource, request, "Executed", "replayed", null);
        foreach (var code in RefundFailureCodes.All)
        {
            await InsertExecutionAsync(schema.DataSource, request, "Failed", "refused", code);
        }

        await InsertExecutionAsync(schema.DataSource, request, "DeadLettered", null, null);

        // Rejected: another actor, attempt 0, and every inconsistent combination.
        (string Actor, int Attempt, string Outcome, string? BackendResult, string? FailureCode)[] invalid =
        [
            ("approver", 1, "Executed", "refunded", null),
            ("Executor", 1, "Executed", "refunded", null),
            ("executor", 0, "Executed", "refunded", null),
            ("executor", 1, "Executed", null, null),
            ("executor", 1, "Executed", "refused", null),
            ("executor", 1, "Executed", "refunded", "not_client"),
            ("executor", 1, "Failed", "refused", null),
            ("executor", 1, "Failed", "refunded", "not_client"),
            ("executor", 1, "Failed", "replayed", "not_client"),
            ("executor", 1, "Failed", null, "not_client"),
            ("executor", 1, "Failed", "refused", "bogus_code"),
            ("executor", 1, "DeadLettered", "refunded", null),
            ("executor", 1, "DeadLettered", null, "not_client"),
            ("executor", 1, "Approved", null, null),
            ("executor", 1, "Executed", "REFUNDED", null),
        ];
        foreach (var (actor, attempt, outcome, backendResult, failureCode) in invalid)
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertExecutionAsync(schema.DataSource, request, outcome, backendResult, failureCode, actor, attempt));
            Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
        }

        // Append-only: UPDATE, DELETE and TRUNCATE all fail and change nothing.
        foreach (var sql in new[]
        {
            "UPDATE refund_executions SET outcome = 'Failed' WHERE id = $1",
            "DELETE FROM refund_executions WHERE id = $1",
        })
        {
            await using var command = schema.DataSource.CreateCommand(sql);
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row });
            var exception = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, exception.SqlState);
        }

        var truncate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(schema.DataSource, "TRUNCATE refund_executions"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, truncate.SqlState);
        Assert.Equal(3L + RefundFailureCodes.All.Count, await CountExecutionsAsync(schema.DataSource, request));
    }

    [Fact]
    public async Task ListDue_DueApprovedOnlyNeverAttemptedFirstThenLeastRecentlyAttempted()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var acmeTicket = await AddTicketAsync(schema.DataSource, "acme");
        var globexTicket = await AddTicketAsync(schema.DataSource, "globex");
        var now = Utc();

        var newestNever = await InsertAsync(schema.DataSource, "acme", acmeTicket, "Approved", now.AddMinutes(3));
        var oldestNever = await InsertAsync(schema.DataSource, "globex", globexTicket, "Approved", now.AddMinutes(1));
        var attemptedLater = await InsertAsync(
            schema.DataSource, "acme", acmeTicket, "Approved", now.AddMinutes(-10), attemptCount: 1, lastAttemptAt: now.AddMinutes(-2), nextAttemptAt: now.AddMinutes(-1));
        var attemptedEarlier = await InsertAsync(
            schema.DataSource, "globex", globexTicket, "Approved", now.AddMinutes(-5), attemptCount: 2, lastAttemptAt: now.AddMinutes(-4), nextAttemptAt: now);
        await InsertAsync(
            schema.DataSource, "acme", acmeTicket, "Approved", now.AddMinutes(-20), attemptCount: 1, lastAttemptAt: now.AddMinutes(-30), nextAttemptAt: now.AddTicks(10));
        await InsertAsync(schema.DataSource, "acme", acmeTicket, "Rejected", now);
        await InsertAsync(schema.DataSource, "acme", acmeTicket, "Executed", now, executedAt: now);
        await InsertAsync(schema.DataSource, "acme", acmeTicket, "DeadLettered", now, executedAt: now, attemptCount: 5);
        await InsertAsync(schema.DataSource, "acme", acmeTicket, "Pending", decided: null);

        var store = new PostgresRefundExecutionStore(schema.DataSource);

        Assert.Equal(
            [new(oldestNever, "globex"), new(newestNever, "acme"), new(attemptedEarlier, "globex"), new(attemptedLater, "acme")],
            await store.ListDueAsync(now, 10, Ct));
        Assert.Equal([new ApprovedRefundKey(oldestNever, "globex"), new(newestNever, "acme")], await store.ListDueAsync(now, 2, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListDueAsync(now, 0, Ct));
    }

    [Fact]
    public async Task Claim_DueApproved_CountsAttemptAndBackoffBeforeAnyBackendCall()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var now = Utc();

        Assert.Equal(new RefundClaimResult.Claimed(1), await store.ClaimAsync(id, "acme", now, Policy, Ct));
        // Committed: another connection sees it at once.
        Assert.Equal((1, now, now.AddMinutes(1)), await ReadAttemptsAsync(schema.DataSource, id));

        // Not due again before next_attempt_at: nothing changes.
        Assert.Equal(new RefundClaimResult.NotDue(), await store.ClaimAsync(id, "acme", now.AddSeconds(59), Policy, Ct));
        Assert.Equal((1, now, now.AddMinutes(1)), await ReadAttemptsAsync(schema.DataSource, id));
        Assert.Empty(await store.ListDueAsync(now.AddSeconds(59), 10, Ct));

        // Due exactly at next_attempt_at: attempt 2 waits twice as long.
        var later = now.AddMinutes(1);
        Assert.Equal(new RefundClaimResult.Claimed(2), await store.ClaimAsync(id, "acme", later, Policy, Ct));
        Assert.Equal((2, later, later.AddMinutes(2)), await ReadAttemptsAsync(schema.DataSource, id));
        Assert.Equal(("Approved", null, null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal(0L, await CountExecutionsAsync(schema.DataSource, id));
    }

    [Fact]
    public async Task Claim_NotApprovedLockedMissingOrOtherTenant_ChangesNothing()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var approved = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var rejected = await InsertAsync(schema.DataSource, "acme", ticket, "Rejected", Utc());
        var deadLettered = await InsertAsync(schema.DataSource, "acme", ticket, "DeadLettered", Utc(), executedAt: Utc(), attemptCount: 3);
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var now = Utc();

        Assert.Equal(new RefundClaimResult.Skipped(), await store.ClaimAsync(approved, "globex", now, Policy, Ct));
        Assert.Equal(new RefundClaimResult.Skipped(), await store.ClaimAsync(Guid.CreateVersion7(), "acme", now, Policy, Ct));
        Assert.Equal(new RefundClaimResult.NotApproved(RefundRequestStatus.Rejected), await store.ClaimAsync(rejected, "acme", now, Policy, Ct));
        Assert.Equal(
            new RefundClaimResult.NotApproved(RefundRequestStatus.DeadLettered), await store.ClaimAsync(deadLettered, "acme", now, Policy, Ct));

        // Locked by an executor that holds the row: skipped, not waited for.
        await using (var connection = await schema.DataSource.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM refund_requests WHERE id = $1 FOR UPDATE", connection, transaction))
            {
                lockRow.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = approved });
                await lockRow.ExecuteNonQueryAsync(Ct);
            }

            Assert.Equal(new RefundClaimResult.Skipped(), await store.ClaimAsync(approved, "acme", now, Policy, Ct));
        }

        Assert.Equal((0, null, null), await ReadAttemptsAsync(schema.DataSource, approved));
        Assert.Equal((0, null, null), await ReadAttemptsAsync(schema.DataSource, rejected));
        Assert.Equal((3, null, null), await ReadAttemptsAsync(schema.DataSource, deadLettered));
    }

    [Fact]
    public async Task Claim_MaxAttemptsReached_DeadLettersWithTicketAndAuditRowInOneTransaction()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var last = Utc().AddMinutes(-10);
        var id = await InsertAsync(
            schema.DataSource, "acme", ticket, "Approved", Utc(), attemptCount: 3, lastAttemptAt: last, nextAttemptAt: last.AddMinutes(4));
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var now = Utc();

        var result = await store.ClaimAsync(id, "acme", now, Policy, Ct);

        Assert.Equal(new RefundClaimResult.DeadLettered(ticket, true, 3), result);
        Assert.Equal(("DeadLettered", now, null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal((3, last, last.AddMinutes(4)), await ReadAttemptsAsync(schema.DataSource, id));
        Assert.Equal((RefundExecutionAnswers.DeadLettered, now), await ReadTicketAsync(schema.DataSource, ticket));
        Assert.Equal(
            [("executor", 3, now, "DeadLettered", null, null, 450.00m, "USD", "acme")],
            await ReadExecutionsAsync(schema.DataSource, id));
        Assert.Empty(await store.ListDueAsync(now, 10, Ct));
        Assert.Equal(new RefundClaimResult.NotApproved(RefundRequestStatus.DeadLettered), await store.ClaimAsync(id, "acme", now, Policy, Ct));
    }

    [Fact]
    public async Task Claim_DeadLetterWithMissingTicket_ReportsTicketNotUpdated()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        // The request points at another tenant's ticket: the tenant-scoped ticket update matches no row.
        var otherTenantTicket = await AddTicketAsync(schema.DataSource, "globex");
        var id = await InsertAsync(schema.DataSource, "acme", otherTenantTicket, "Approved", Utc(), attemptCount: 3);

        var result = await new PostgresRefundExecutionStore(schema.DataSource).ClaimAsync(id, "acme", Utc(), Policy, Ct);

        Assert.Equal(new RefundClaimResult.DeadLettered(otherTenantTicket, false, 3), result);
        Assert.Equal("DeadLettered", (await ReadRequestAsync(schema.DataSource, id)).Status);
        Assert.Equal((null, null), await ReadTicketAsync(schema.DataSource, otherTenantTicket));
        Assert.Equal(1L, await CountExecutionsAsync(schema.DataSource, id));
    }

    [Fact]
    public async Task Execute_Executed_UpdatesRequestTicketAndAuditRowTogether()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var attempt = await ClaimAsync(store, id);
        var executedAt = Utc();
        ApprovedRefund? seen = null;

        var result = await store.ExecuteAsync(id, "acme", attempt, (refund, _) =>
        {
            seen = refund;
            return Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Replayed, null, executedAt, Answer));
        }, Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Executed, ticket, true), result);
        Assert.NotNull(seen);
        Assert.Equal(
            (id, "acme", ticket, "usr-1001", "ord-1001", 450.00m, "USD"),
            (seen.Id, seen.TenantId, seen.TicketId, seen.RequesterId, seen.OrderId, seen.Amount, seen.Currency));
        Assert.Equal(["pay-1", "pay-2"], seen.PaymentIds);
        Assert.Equal(RefundRequestKind.Refund, seen.Kind);
        Assert.Equal(("Executed", executedAt, null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal((Answer, executedAt), await ReadTicketAsync(schema.DataSource, ticket));
        Assert.Equal(
            [("executor", 1, executedAt, "Executed", "replayed", null, 450.00m, "USD", "acme")],
            await ReadExecutionsAsync(schema.DataSource, id));

        // Executed once: a second run finds it no longer Approved and never calls back.
        var again = await store.ExecuteAsync(id, "acme", attempt, (_, _) => throw new InvalidOperationException("must not be called"), Ct);
        Assert.Equal(new RefundExecutionStoreResult.NotApproved(RefundRequestStatus.Executed), again);
        Assert.Equal(1L, await CountExecutionsAsync(schema.DataSource, id));
    }

    [Fact]
    public async Task Execute_Clawback_PassesTheStoredKind()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc(), kind: "clawback");
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var attempt = await ClaimAsync(store, id);
        ApprovedRefund? seen = null;

        await store.ExecuteAsync(id, "acme", attempt, (refund, _) =>
        {
            seen = refund;
            return Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, Utc(), Answer));
        }, Ct);

        Assert.Equal(RefundRequestKind.Clawback, seen?.Kind);
    }

    [Theory]
    [InlineData("Executed")]
    [InlineData("Failed")]
    public async Task Execute_PartialApproval_SendsAndRecordsTheApprovedAmount(string outcome)
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc(), approvedAmount: 225.00m);
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var attempt = await ClaimAsync(store, id);
        var executedAt = Utc();
        ApprovedRefund? seen = null;
        var record = outcome == "Executed"
            ? new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, executedAt, "Your refund of 225.00 USD for order ord-1001 has been issued.")
            : new RefundExecutionRecord(RefundRequestStatus.Failed, RefundBackendResult.Refused, "amount_mismatch", executedAt, RefundExecutionAnswers.Failed("ord-1001"));

        await store.ExecuteAsync(id, "acme", attempt, (refund, _) =>
        {
            seen = refund;
            return Task.FromResult(record);
        }, Ct);

        // The callback gets both amounts; the audit row carries the approved one.
        Assert.Equal((450.00m, 225.00m), (seen?.Amount, seen?.ApprovedAmount));
        var row = Assert.Single(await ReadExecutionsAsync(schema.DataSource, id));
        Assert.Equal((outcome, 225.00m, "USD"), (row.Outcome, row.Amount, row.Currency));
        Assert.Equal((record.TicketAnswer, executedAt), await ReadTicketAsync(schema.DataSource, ticket));
    }

    [Fact]
    public async Task Claim_PartialApprovalDeadLettered_RecordsTheApprovedAmount()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc(), attemptCount: 3, approvedAmount: 225.00m);
        var now = Utc();

        Assert.IsType<RefundClaimResult.DeadLettered>(await new PostgresRefundExecutionStore(schema.DataSource).ClaimAsync(id, "acme", now, Policy, Ct));

        Assert.Equal(
            [("executor", 3, now, "DeadLettered", null, null, 225.00m, "USD", "acme")],
            await ReadExecutionsAsync(schema.DataSource, id));
    }

    [Fact]
    public async Task Execute_ApprovedRowWithoutApprovedAmount_ThrowsBeforeTheCallback()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var attempt = await ClaimAsync(store, id);
        var attempts = await ReadAttemptsAsync(schema.DataSource, id);

        // Impossible after migration 0010; forced here by dropping the check in this temporary schema.
        await ExecuteAsync(schema.DataSource, "ALTER TABLE refund_requests DROP CONSTRAINT refund_requests_approved_amount_status_check");
        await ExecuteAsync(schema.DataSource, $"UPDATE refund_requests SET approved_amount = NULL WHERE id = '{id}'");
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ExecuteAsync(id, "acme", attempt, (_, _) =>
        {
            called = true;
            throw new InvalidOperationException("must not be called");
        }, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ClaimAsync(id, "acme", Utc(), Policy, Ct));

        Assert.False(called);
        Assert.Equal(("Approved", null, null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal(attempts, await ReadAttemptsAsync(schema.DataSource, id));
        Assert.Equal(0L, await CountExecutionsAsync(schema.DataSource, id));
        Assert.Equal((null, null), await ReadTicketAsync(schema.DataSource, ticket));
    }

    [Fact]
    public async Task ReadLocked_ByColumnName_WhateverTheColumnOrder()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var nextAttemptAt = Utc().AddMinutes(10);
        var id = await InsertAsync(
            schema.DataSource, "acme", ticket, "Approved", Utc(), attemptCount: 2, lastAttemptAt: Utc(), nextAttemptAt: nextAttemptAt,
            kind: "clawback", approvedAmount: 225.00m);

        // The columns reversed, with an extra column first: a positional read would take every value from the wrong column.
        await using (var command = schema.DataSource.CreateCommand("""
            SELECT 'extra' AS extra, approved_amount, kind, next_attempt_at, attempt_count, status, currency, amount, payment_ids, order_id,
                requester_id, ticket_id
            FROM refund_requests WHERE id = $1
            """))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));

            var locked = await PostgresRefundExecutionStore.ReadLockedAsync(reader, id, "acme", Ct);

            var refund = locked.Refund;
            Assert.Equal(
                (id, "acme", ticket, "usr-1001", "ord-1001", 450.00m, "USD", RefundRequestKind.Clawback),
                (refund.Id, refund.TenantId, refund.TicketId, refund.RequesterId, refund.OrderId, refund.Amount, refund.Currency, refund.Kind));
            Assert.Equal(["pay-1", "pay-2"], refund.PaymentIds);
            Assert.Equal(225.00m, refund.ApprovedAmount);
            Assert.Equal((RefundRequestStatus.Approved, 2, (DateTimeOffset?)nextAttemptAt), (locked.Status, locked.AttemptCount, locked.NextAttemptAt));
        }

        // A column missing from the query fails loudly instead of reading another column's value.
        await using (var command = schema.DataSource.CreateCommand(
            "SELECT ticket_id, requester_id, order_id, payment_ids, amount, currency, status, attempt_count, next_attempt_at FROM refund_requests WHERE id = $1"))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));

            await Assert.ThrowsAsync<IndexOutOfRangeException>(() => PostgresRefundExecutionStore.ReadLockedAsync(reader, id, "acme", Ct));
        }
    }

    [Fact]
    public async Task Execute_Failed_RecordsFailureReasonAndAuditRow()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var attempt = await ClaimAsync(store, id);
        var executedAt = Utc();
        const string failedAnswer = "Your refund for order ord-1001 could not be issued. A human support agent will follow up.";

        var result = await store.ExecuteAsync(id, "acme", attempt, (_, _) =>
            Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Failed, RefundBackendResult.Refused, "amount_mismatch", executedAt, failedAnswer)), Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Failed, ticket, true), result);
        Assert.Equal(("Failed", executedAt, "amount_mismatch"), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal((failedAnswer, executedAt), await ReadTicketAsync(schema.DataSource, ticket));
        Assert.Equal(
            [("executor", 1, executedAt, "Failed", "refused", "amount_mismatch", 450.00m, "USD", "acme")],
            await ReadExecutionsAsync(schema.DataSource, id));
    }

    [Fact]
    public async Task Execute_TicketMissing_RecordsOutcomeAndReportsIt()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var otherTenantTicket = await AddTicketAsync(schema.DataSource, "globex");
        var id = await InsertAsync(schema.DataSource, "acme", otherTenantTicket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var attempt = await ClaimAsync(store, id);

        var result = await store.ExecuteAsync(id, "acme", attempt, (_, _) =>
            Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, Utc(), Answer)), Ct);

        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Executed, otherTenantTicket, false), result);
        Assert.Equal("Executed", (await ReadRequestAsync(schema.DataSource, id)).Status);
        Assert.Equal((null, null), await ReadTicketAsync(schema.DataSource, otherTenantTicket));
        Assert.Equal(1L, await CountExecutionsAsync(schema.DataSource, id));
    }

    [Fact]
    public async Task Execute_CallbackThrows_RollsBackEverythingButKeepsTheAttempt()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var claimedAt = Utc();
        var attempt = Assert.IsType<RefundClaimResult.Claimed>(await store.ClaimAsync(id, "acme", claimedAt, Policy, Ct)).Attempt;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ExecuteAsync(id, "acme", attempt, (_, _) => throw new InvalidOperationException("backend down"), Ct));
        // An invalid record is refused before anything is written.
        await Assert.ThrowsAsync<ArgumentException>(() => store.ExecuteAsync(id, "acme", attempt, (_, _) =>
            Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Failed, RefundBackendResult.Refused, "bogus_code", Utc(), Answer)), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ExecuteAsync(id, "acme", attempt, (_, _) =>
            Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refused, null, Utc(), Answer)), Ct));
        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ExecuteAsync(id, "acme", attempt, async (_, token) =>
        {
            await cancelled.CancelAsync();
            token.ThrowIfCancellationRequested();
            return new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, Utc(), Answer);
        }, cancelled.Token));

        Assert.Equal(("Approved", null, null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal((null, null), await ReadTicketAsync(schema.DataSource, ticket));
        Assert.Equal(0L, await CountExecutionsAsync(schema.DataSource, id));
        Assert.Equal((1, claimedAt, claimedAt.AddMinutes(1)), await ReadAttemptsAsync(schema.DataSource, id));
        Assert.Equal([new ApprovedRefundKey(id, "acme")], await store.ListDueAsync(claimedAt.AddMinutes(1), 10, Ct));
    }

    [Fact]
    public async Task Execute_StaleAttempt_SkipsWithoutCallingBack()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var now = Utc();
        var first = Assert.IsType<RefundClaimResult.Claimed>(await store.ClaimAsync(id, "acme", now, Policy, Ct)).Attempt;
        // Another run claimed it again after the backoff.
        Assert.Equal(new RefundClaimResult.Claimed(2), await store.ClaimAsync(id, "acme", now.AddMinutes(1), Policy, Ct));
        var called = false;

        var result = await store.ExecuteAsync(id, "acme", first, (_, _) =>
        {
            called = true;
            return Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, Utc(), Answer));
        }, Ct);

        Assert.Equal(new RefundExecutionStoreResult.Skipped(), result);
        Assert.False(called);
        Assert.Equal(("Approved", null, null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal(0L, await CountExecutionsAsync(schema.DataSource, id));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ExecuteAsync(id, "acme", 0, (_, _) => throw new InvalidOperationException("must not be called"), Ct));
    }

    [Fact]
    public async Task Execute_ConcurrentOnSameRow_SecondIsSkipped()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var id = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc());
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        var attempt = await ClaimAsync(store, id);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executedAt = Utc();

        var first = store.ExecuteAsync(id, "acme", attempt, async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
            return new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, executedAt, Answer);
        }, Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var calledSecond = false;
        var second = await store.ExecuteAsync(id, "acme", attempt, (_, _) =>
        {
            calledSecond = true;
            return Task.FromResult(new RefundExecutionRecord(RefundRequestStatus.Executed, RefundBackendResult.Refunded, null, executedAt, Answer));
        }, Ct);
        // A claim while the row is held is skipped too.
        var claim = await store.ClaimAsync(id, "acme", executedAt.AddHours(1), Policy, Ct);
        release.SetResult();

        Assert.Equal(new RefundExecutionStoreResult.Skipped(), second);
        Assert.Equal(new RefundClaimResult.Skipped(), claim);
        Assert.False(calledSecond);
        Assert.Equal(new RefundExecutionStoreResult.Recorded(RefundRequestStatus.Executed, ticket, true), await first);
        Assert.Equal(("Executed", executedAt, null), await ReadRequestAsync(schema.DataSource, id));
        Assert.Equal(1L, await CountExecutionsAsync(schema.DataSource, id));
    }

    [Fact]
    public async Task Execute_OtherTenantUnknownOrNotApproved_NeverCallsBack()
    {
        SkipUnlessOptedIn();
        await using var schema = await TempSchema.CreateAsync();
        await MigrateAsync(schema.DataSource);
        var ticket = await AddTicketAsync(schema.DataSource, "acme");
        var approved = await InsertAsync(schema.DataSource, "acme", ticket, "Approved", Utc(), attemptCount: 1);
        var pending = await InsertAsync(schema.DataSource, "acme", ticket, "Pending", decided: null);
        var rejected = await InsertAsync(schema.DataSource, "acme", ticket, "Rejected", Utc());
        var failed = await InsertAsync(schema.DataSource, "acme", ticket, "Failed", Utc(), executedAt: Utc(), failureReason: "not_client");
        var deadLettered = await InsertAsync(schema.DataSource, "acme", ticket, "DeadLettered", Utc(), executedAt: Utc(), attemptCount: 1);
        var store = new PostgresRefundExecutionStore(schema.DataSource);
        Func<ApprovedRefund, CancellationToken, Task<RefundExecutionRecord>> mustNotRun =
            (_, _) => throw new InvalidOperationException("must not be called");

        Assert.Equal(new RefundExecutionStoreResult.Skipped(), await store.ExecuteAsync(approved, "globex", 1, mustNotRun, Ct));
        Assert.Equal(new RefundExecutionStoreResult.Skipped(), await store.ExecuteAsync(Guid.CreateVersion7(), "acme", 1, mustNotRun, Ct));
        Assert.Equal(new RefundExecutionStoreResult.NotApproved(RefundRequestStatus.Pending), await store.ExecuteAsync(pending, "acme", 1, mustNotRun, Ct));
        Assert.Equal(new RefundExecutionStoreResult.NotApproved(RefundRequestStatus.Rejected), await store.ExecuteAsync(rejected, "acme", 1, mustNotRun, Ct));
        Assert.Equal(new RefundExecutionStoreResult.NotApproved(RefundRequestStatus.Failed), await store.ExecuteAsync(failed, "acme", 1, mustNotRun, Ct));
        Assert.Equal(
            new RefundExecutionStoreResult.NotApproved(RefundRequestStatus.DeadLettered), await store.ExecuteAsync(deadLettered, "acme", 1, mustNotRun, Ct));
        Assert.Equal(("Approved", null, null), await ReadRequestAsync(schema.DataSource, approved));
    }

    private static async Task<int> ClaimAsync(PostgresRefundExecutionStore store, Guid id) =>
        Assert.IsType<RefundClaimResult.Claimed>(await store.ClaimAsync(id, "acme", Utc(), Policy, Ct)).Attempt;

    private static async Task<(string Status, DateTimeOffset? ExecutedAt, string? FailureReason)> ReadRequestAsync(
        NpgsqlDataSource dataSource, Guid id)
    {
        await using var command = dataSource.CreateCommand("SELECT status, executed_at, failure_reason FROM refund_requests WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (
            reader.GetString(0),
            await reader.IsDBNullAsync(1, Ct) ? null : reader.GetFieldValue<DateTimeOffset>(1),
            await reader.IsDBNullAsync(2, Ct) ? null : reader.GetString(2));
    }

    private static async Task<(int AttemptCount, DateTimeOffset? LastAttemptAt, DateTimeOffset? NextAttemptAt)> ReadAttemptsAsync(
        NpgsqlDataSource dataSource, Guid id)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT attempt_count, last_attempt_at, next_attempt_at FROM refund_requests WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (
            reader.GetInt32(0),
            await reader.IsDBNullAsync(1, Ct) ? null : reader.GetFieldValue<DateTimeOffset>(1),
            await reader.IsDBNullAsync(2, Ct) ? null : reader.GetFieldValue<DateTimeOffset>(2));
    }

    private static async Task<(string? Answer, DateTimeOffset? AnsweredAt)> ReadTicketAsync(NpgsqlDataSource dataSource, Guid id)
    {
        await using var command = dataSource.CreateCommand("SELECT answer, answered_at FROM tickets WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (
            await reader.IsDBNullAsync(0, Ct) ? null : reader.GetString(0),
            await reader.IsDBNullAsync(1, Ct) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    private static async Task<List<(string Actor, int Attempt, DateTimeOffset RecordedAt, string Outcome, string? BackendResult, string? FailureCode, decimal Amount, string Currency, string TenantId)>>
        ReadExecutionsAsync(NpgsqlDataSource dataSource, Guid requestId)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT actor, attempt, recorded_at, outcome, backend_result, failure_code, amount, currency, tenant_id
            FROM refund_executions WHERE refund_request_id = $1 ORDER BY recorded_at
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = requestId });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(string, int, DateTimeOffset, string, string?, string?, decimal, string, string)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((
                reader.GetString(0),
                reader.GetInt32(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetString(3),
                await reader.IsDBNullAsync(4, Ct) ? null : reader.GetString(4),
                await reader.IsDBNullAsync(5, Ct) ? null : reader.GetString(5),
                reader.GetDecimal(6),
                reader.GetString(7),
                reader.GetString(8)));
        }

        return rows;
    }

    private static async Task<long> CountExecutionsAsync(NpgsqlDataSource dataSource, Guid requestId)
    {
        await using var command = dataSource.CreateCommand("SELECT count(*) FROM refund_executions WHERE refund_request_id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = requestId });
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<Guid> InsertExecutionAsync(
        NpgsqlDataSource dataSource,
        Guid requestId,
        string outcome,
        string? backendResult,
        string? failureCode,
        string actor = "executor",
        int attempt = 1)
    {
        var id = Guid.CreateVersion7();
        await using var command = dataSource.CreateCommand("""
            INSERT INTO refund_executions
                (id, tenant_id, refund_request_id, actor, attempt, recorded_at, outcome, backend_result, failure_code, amount, currency)
            VALUES ($1, 'acme', $2, $3, $4, now(), $5, $6, $7, 450.00, 'USD')
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = requestId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = actor });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = attempt });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = outcome });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)backendResult ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)failureCode ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(Ct);
        return id;
    }

    private static Task<IReadOnlyList<Migration>> MigrateAsync(NpgsqlDataSource dataSource, IReadOnlyList<Migration>? migrations = null) =>
        new PostgresMigrationRunner(dataSource, migrations ?? MigrationCatalog.Embedded, NullLogger<PostgresMigrationRunner>.Instance)
            .MigrateAsync(Ct);

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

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

    /// <summary>
    /// A request for ord-1001 (pay-1, pay-2, 450.00 USD); decided by "jane" at <paramref name="decided"/> unless it is
    /// null. <paramref name="legacy"/> leaves out the attempt and kind columns, like a row written before migration 0007.
    /// </summary>
    private static async Task<Guid> InsertAsync(
        NpgsqlDataSource dataSource,
        string tenantId,
        Guid ticketId,
        string status,
        DateTimeOffset? decided,
        DateTimeOffset? executedAt = null,
        string? failureReason = null,
        int attemptCount = 0,
        DateTimeOffset? lastAttemptAt = null,
        DateTimeOffset? nextAttemptAt = null,
        bool legacy = false,
        string kind = "refund",
        decimal? approvedAmount = null)
    {
        var id = Guid.CreateVersion7();
        // An approved row (Approved and later) has an approved amount: the full 450.00 unless given.
        approvedAmount ??= status is "Approved" or "Executed" or "Failed" or "DeadLettered" ? 450.00m : null;
        await using var command = dataSource.CreateCommand(legacy
            ? """
                INSERT INTO refund_requests
                    (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at,
                     decided_at, decided_by, executed_at, failure_reason)
                VALUES ($1, $2, $3, 'usr-1001', 'ord-1001', ARRAY['pay-1', 'pay-2'], 450.00, 'USD', 'Wrong logo', $4, now(),
                     $5, $6, $7, $8)
                """
            : """
                INSERT INTO refund_requests
                    (id, tenant_id, ticket_id, requester_id, order_id, payment_ids, amount, currency, reason, status, created_at,
                     decided_at, decided_by, executed_at, failure_reason, kind, attempt_count, last_attempt_at, next_attempt_at,
                     approved_amount)
                VALUES ($1, $2, $3, 'usr-1001', 'ord-1001', ARRAY['pay-1', 'pay-2'], 450.00, 'USD', 'Wrong logo', $4, now(),
                     $5, $6, $7, $8, $9, $10, $11, $12, $13)
                """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ticketId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = status });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)decided ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = decided is null ? DBNull.Value : (object)"jane", NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)executedAt ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)failureReason ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        if (!legacy)
        {
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = kind });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = attemptCount });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)lastAttemptAt ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)nextAttemptAt ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)approvedAmount ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Numeric });
        }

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
            var name = $"refund_exec_test_{Guid.NewGuid():N}";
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
