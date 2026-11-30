using SupportPilot.AgentWorker.Tickets;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddTicketConsumer(builder.Configuration);

var host = builder.Build();
host.Run();

public partial class Program;
