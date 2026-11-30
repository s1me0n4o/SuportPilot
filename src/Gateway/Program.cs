using SupportPilot.Gateway;
using SupportPilot.Gateway.Tickets;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();
builder.Services.AddTickets(builder.Configuration);

var app = builder.Build();

app.UseMiddleware<RequestBodySizeLimitMiddleware>();
app.MapHealthChecks(HealthEndpoints.Path);
app.MapTicketEndpoints();

app.Run();

public partial class Program;
