using SupportPilot.Database;
using SupportPilot.Gateway;
using SupportPilot.Gateway.Authentication;
using SupportPilot.Gateway.Refunds;
using SupportPilot.Gateway.Refunds.Execution;
using SupportPilot.Gateway.Tickets;
using Npgsql;
using SupportPilot.Marketplace;

if (ApiKeyCommand.IsRequested(args))
{
    // `dotnet run --project src/Gateway -- new-api-key <tenant> [--role RefundApprover --approver <name>]`:
    // print a new key and its config entry, then exit.
    return ApiKeyCommand.Run(args, Console.Out, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();
builder.Services.AddApiKeyAuthentication(builder.Configuration);
builder.Services.AddTickets(builder.Configuration);
builder.Services.AddRefundRequests(builder.Configuration);
// The sample marketplace with the shared refund ledger in PostgreSQL, over the data source AddTickets registers: the
// McpServer processes read the same ledger, and it survives a restart.
builder.Services.AddLedgerMarketplaceWithRefunds(sp => sp.GetRequiredService<NpgsqlDataSource>());
builder.Services.AddRefundExecution(builder.Configuration);
builder.Services.AddDatabaseMigrations(builder.Configuration);

var app = builder.Build();

if (MigrationCommand.IsRequested(args))
{
    // `dotnet run --project src/Gateway -- migrate`: apply migrations and exit without starting the server.
    return await MigrationCommand.RunAsync(app.Services, CancellationToken.None);
}

// Authentication runs before the body size limit, so a request without a valid key gets 401
// before its body is inspected or read. The rate limiter runs after authorization, so a request with no key,
// an invalid key or the wrong role gets 401 or 403 without using up any key's budget.
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseMiddleware<RequestBodySizeLimitMiddleware>();
app.MapHealthChecks(HealthEndpoints.Path);
app.MapTicketEndpoints();
app.MapRefundRequestEndpoints();

await app.RunAsync();
return 0;

public partial class Program;
