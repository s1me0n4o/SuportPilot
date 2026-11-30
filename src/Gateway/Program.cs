using SupportPilot.Gateway;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();

var app = builder.Build();

app.MapHealthChecks(HealthEndpoints.Path);

app.Run();

public partial class Program;
