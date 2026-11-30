using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Shared.Tickets;
using Microsoft.Extensions.Logging;

namespace SupportPilot.AgentWorker.Tests.Tickets;

public class LoggingTicketHandlerTests
{
    [Fact]
    public async Task Logs_IdAndTenant_NotContent()
    {
        var provider = new CapturingLoggerProvider();
        using var factory = provider.CreateFactory();
        var ticket = new TicketSubmitted(
            Guid.Parse("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"),
            "acme",
            "requester-secret-7",
            "Subject secret",
            "Body secret ✓",
            DateTimeOffset.UtcNow);

        await new LoggingTicketHandler(factory.CreateLogger<LoggingTicketHandler>())
            .HandleAsync(ticket, TestContext.Current.CancellationToken);

        var logs = provider.AllText;
        Assert.Contains($"Ticket {ticket.TicketId} for tenant acme received", logs);
        Assert.DoesNotContain(ticket.Subject, logs);
        Assert.DoesNotContain(ticket.Body, logs);
        Assert.DoesNotContain(ticket.RequesterId, logs);
    }
}
