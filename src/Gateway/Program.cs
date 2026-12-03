using SupportPilot.Database;
using SupportPilot.Gateway;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Gateway.Tickets;

if (ApiKeyCommand.IsRequested(args))
{
    // `dotnet run --project src/Gateway -- new-api-key <tenant> [--role RefundApprover]`: print a new key and its
    // config entry, then exit.
    return ApiKeyCommand.Run(args, Console.Out, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();
builder.Services.AddApiKeyAuthentication(builder.Configuration);
builder.Services.AddTickets(builder.Configuration);
builder.Services.AddRefundRequests();
builder.Services.AddDatabaseMigrations(builder.Configuration);

var app = builder.Build();

if (MigrationCommand.IsRequested(args))
{
    // `dotnet run --project src/Gateway -- migrate`: apply migrations and exit without starting the server.
    return await MigrationCommand.RunAsync(app.Services, CancellationToken.None);
}

// Authentication runs before the body size limit, so a request without a valid key gets 401
// before its body is inspected or read.
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<RequestBodySizeLimitMiddleware>();
app.MapHealthChecks(HealthEndpoints.Path);
app.MapTicketEndpoints();
app.MapRefundRequestEndpoints();

await app.RunAsync();
return 0;

public partial class Program;
