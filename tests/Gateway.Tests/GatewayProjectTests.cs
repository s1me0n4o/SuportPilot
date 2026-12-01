using System.Text.Json;

namespace SupportPilot.Gateway.Tests;

public class GatewayProjectTests
{
    [Fact]
    public void Program_IsDefinedInTheGatewayAssembly()
    {
        Assert.Equal("Gateway", typeof(Program).Assembly.GetName().Name);
    }

    [Fact]
    public void AppSettings_ContainNoApiKeys()
    {
        var gatewayDir = Path.Combine(FindRepoRoot(), "src", "Gateway");
        var files = Directory.GetFiles(gatewayDir, "appsettings*.json");
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            using var document = JsonDocument.Parse(
                File.ReadAllText(file),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

            var apiKeys = document.RootElement.EnumerateObject()
                .FirstOrDefault(property => string.Equals(property.Name, "ApiKeys", StringComparison.OrdinalIgnoreCase));
            if (apiKeys.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var keys = apiKeys.Value.EnumerateObject()
                .FirstOrDefault(property => string.Equals(property.Name, "Keys", StringComparison.OrdinalIgnoreCase));
            Assert.True(
                keys.Value.ValueKind == JsonValueKind.Undefined
                || (keys.Value.ValueKind == JsonValueKind.Array && keys.Value.GetArrayLength() == 0),
                $"{Path.GetFileName(file)} must not configure ApiKeys:Keys.");
        }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SupportPilot.sln")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"No directory from '{AppContext.BaseDirectory}' upwards contains SupportPilot.sln.");
    }
}
