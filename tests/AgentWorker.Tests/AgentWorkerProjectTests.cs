namespace SupportPilot.AgentWorker.Tests;

public class AgentWorkerProjectTests
{
    [Fact]
    public void Program_IsDefinedInTheAgentWorkerAssembly()
    {
        Assert.Equal("AgentWorker", typeof(Program).Assembly.GetName().Name);
    }
}
