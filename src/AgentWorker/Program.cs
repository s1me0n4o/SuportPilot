using SupportPilot.AgentWorker.Answering;
using SupportPilot.AgentWorker.Evals;
using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Database;

var evalRun = EvalRunCommand.IsRequested(args);

// eval-run's own options never reach the host configuration: its settings come from appsettings, user secrets and
// environment variables only, so --cases and --out cannot collide with a configuration key.
var builder = Host.CreateApplicationBuilder(evalRun ? [] : args);

builder.Services.AddTicketConsumer(builder.Configuration);
builder.Services.AddTicketAnswering(builder.Configuration);
builder.Services.AddDatabaseMigrations(builder.Configuration);

var host = builder.Build();

if (evalRun)
{
    // `dotnet run --project src/AgentWorker -- eval-run --cases <dir> --out <file>`: run the golden ticket cases
    // through the agent loop and write transcripts, without starting the host (no RabbitMQ consumer, no migrations).
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cancellation.Cancel();
    };
    using (host)
    {
        return await EvalRunCommand.RunAsync(host.Services, args, Console.Out, Console.Error, cancellation.Token);
    }
}

host.Run();
return 0;

public partial class Program;
