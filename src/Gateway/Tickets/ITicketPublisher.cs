using SupportPilot.Shared.Tickets;

namespace SupportPilot.Gateway.Tickets;

public interface ITicketPublisher
{
    Task PublishAsync(TicketSubmitted message, CancellationToken cancellationToken);
}
