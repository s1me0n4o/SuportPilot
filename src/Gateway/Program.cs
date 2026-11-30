using SupportPilot.Database;
using SupportPilot.Gateway;
using SupportPilot.Gateway.Tickets;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();
builder.Services.AddTickets(builder.Configuration);
builder.Services.AddDatabaseMigrations(builder.Configuration);

var app = builder.Build();

if (MigrationCommand.IsRequested(args))
{
    // `dotnet run --project src/Gateway -- migrate`: apply migrations and exit without starting the server.
    return await MigrationCommand.RunAsync(app.Services, CancellationToken.None);
}

app.UseMiddleware<RequestBodySizeLimitMiddleware>();
app.MapHealthChecks(HealthEndpoints.Path);
app.MapTicketEndpoints();

await app.RunAsync();
return 0;

public partial class Program;
