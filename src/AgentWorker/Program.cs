using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Database;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddTicketConsumer(builder.Configuration);
builder.Services.AddTicketAnswering(builder.Configuration);
builder.Services.AddDatabaseMigrations(builder.Configuration);

var host = builder.Build();
host.Run();

public partial class Program;
