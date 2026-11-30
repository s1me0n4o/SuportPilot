namespace SupportPilot.McpServer.Tests;

public class McpServerProjectTests
{
    [Fact]
    public void Program_IsDefinedInTheMcpServerAssembly()
    {
        Assert.Equal("McpServer", typeof(Program).Assembly.GetName().Name);
    }
}
