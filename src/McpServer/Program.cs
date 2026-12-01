using Microsoft.Extensions.Hosting;
using SupportPilot.McpServer;

var host = McpServerHost.CreateBuilder(args).Build();
host.Run();

public partial class Program;
