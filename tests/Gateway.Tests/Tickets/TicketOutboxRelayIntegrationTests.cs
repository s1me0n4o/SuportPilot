using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using SupportPilot.Gateway.Tickets;
using SupportPilot.Gateway.Tickets.Outbox;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tests.Tickets;

/// <summary>
/// Opt-in end-to-end test of the outbox relay against the real PostgreSQL and RabbitMQ from infra/docker-compose.yml.
/// Run with SUPPORTPILOT_INTEGRATION_TESTS=1; override the connection strings with ConnectionStrings__Postgres /
/// ConnectionStrings__RabbitMq. The tickets live in a temporary schema; the message goes to the real
/// <see cref="TicketQueues.Submitted"/> queue and is taken off it again.
/// </summary>
public class TicketOutboxRelayIntegrationTests
{
    private const string DefaultRabbitMq = "amqp://supportpilot:supportpilot@localhost:5672/";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UnpublishedTicket_IsPublishedByRelay()
    {
        OutboxTempSchema.SkipUnlessOptedIn();
        var rabbitMq = Environment.GetEnvironmentVariable("ConnectionStrings__RabbitMq");
        var connectionString = string.IsNullOrWhiteSpace(rabbitMq) ? DefaultRabbitMq : rabbitMq;
        await using var schema = await OutboxTempSchema.CreateAsync();
        await schema.MigrateAsync();

        // Stored but never published, as after a POST /tickets whose inline publish failed.
        var createdAt = OutboxTempSchema.Truncate(DateTimeOffset.UtcNow.AddMinutes(-1));
        var ticket = new Ticket(
            Guid.CreateVersion7(), "acme", "user-42", "Relay subject", "Relay body ✓", TicketStatus.Pending, createdAt);
        await new PostgresTicketStore(schema.DataSource).AddAsync(ticket, Ct);
        Assert.Null(await schema.ReadPublishedAtAsync(ticket.Id));

        await using var publisher = new RabbitMqTicketPublisher(connectionString);
        using var relay = new TicketOutboxRelayService(
            new PostgresTicketOutboxStore(schema.DataSource),
            publisher,
            TimeProvider.System,
            Options.Create(new TicketOptions { DependencyTimeout = TimeSpan.FromSeconds(5) }),
            Options.Create(new TicketOutboxOptions { PollInterval = TimeSpan.FromSeconds(1), BatchSize = 50 }),
            NullLogger<TicketOutboxRelayService>.Instance);

        await relay.StartAsync(Ct);
        try
        {
            var deadline = DateTime.UtcNow + WaitLimit;
            while (await schema.ReadPublishedAtAsync(ticket.Id) is null)
            {
                Assert.True(DateTime.UtcNow < deadline, "The relay did not mark the ticket published in time.");
                await Task.Delay(100, Ct);
            }
        }
        finally
        {
            await relay.StopAsync(Ct);
        }

        Assert.True(relay.ExecuteTask!.IsCompletedSuccessfully);
        var message = await TakeMessageAsync(connectionString, ticket.Id);
        Assert.Equal(
            new TicketSubmitted(ticket.Id, ticket.TenantId, ticket.RequesterId, ticket.Subject, ticket.Body, ticket.CreatedAt),
            message);
    }

    private static async Task<TicketSubmitted?> TakeMessageAsync(string connectionString, Guid ticketId)
    {
        var factory = new ConnectionFactory { Uri = new Uri(connectionString) };
        await using var connection = await factory.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Ct);

        TicketSubmitted? found = null;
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
                else if (result.BasicProperties.MessageId == ticketId.ToString())
                {
                    found = TicketSubmitted.FromUtf8Json(result.Body.Span);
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

        return found;
    }
}
