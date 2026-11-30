namespace SupportPilot.Gateway.Tickets;

public interface ITicketStore
{
    Task AddAsync(Ticket ticket, CancellationToken cancellationToken);
}
