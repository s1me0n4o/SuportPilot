using YamlDotNet.RepresentationModel;

namespace SupportPilot.Infra.Tests;

public class DockerComposeTests
{
    private static readonly YamlMappingNode Compose = LoadCompose();

    [Fact]
    public void ComposeFile_DefinesPostgresAndRabbitMq()
    {
        Assert.False(Compose.Children.ContainsKey(new YamlScalarNode("version")), "The obsolete top-level 'version' key must not be set.");

        var names = Services().Children.Keys.Select(k => ((YamlScalarNode)k).Value ?? "").Order().ToArray();

        Assert.Equal(new[] { "postgres", "rabbitmq" }, names);
    }

    [Theory]
    [InlineData("postgres", "pgvector/pgvector:pg17")]
    [InlineData("rabbitmq", "rabbitmq:4")]
    public void Images_ArePinned_NotLatest(string service, string expectedPrefix)
    {
        var image = Scalar(Service(service), "image");

        Assert.StartsWith(expectedPrefix, image, StringComparison.Ordinal);
        var colon = image.LastIndexOf(':');
        Assert.True(colon > 0 && colon < image.Length - 1, $"Image '{image}' has no explicit tag.");
        Assert.NotEqual("latest", image[(colon + 1)..]);
    }

    [Theory]
    [InlineData("postgres", "pg_isready")]
    [InlineData("rabbitmq", "rabbitmq-diagnostics")]
    public void Services_HaveHealthchecks(string service, string expectedCommand)
    {
        var healthcheck = Assert.IsType<YamlMappingNode>(Service(service)["healthcheck"]);
        var test = Assert.IsType<YamlSequenceNode>(healthcheck["test"]);
        var parts = test.Children.Select(n => ((YamlScalarNode)n).Value ?? "").ToArray();

        Assert.NotEmpty(parts);
        Assert.Contains(parts[0], new[] { "CMD", "CMD-SHELL" });
        Assert.Contains(expectedCommand, string.Join(' ', parts.Skip(1)));
        foreach (var key in new[] { "interval", "timeout", "retries", "start_period" })
        {
            Assert.False(string.IsNullOrWhiteSpace(Scalar(healthcheck, key)), $"{service} healthcheck has no '{key}'.");
        }
    }

    [Theory]
    [InlineData("postgres", new[] { "5432" })]
    [InlineData("rabbitmq", new[] { "5672", "15672" })]
    public void Ports_AreBoundToLoopbackOnly(string service, string[] expectedContainerPorts)
    {
        var ports = Assert.IsType<YamlSequenceNode>(Service(service)["ports"])
            .Children.Select(n => ((YamlScalarNode)n).Value ?? "").ToArray();

        Assert.NotEmpty(ports);
        foreach (var port in ports)
        {
            Assert.StartsWith("127.0.0.1:", port, StringComparison.Ordinal);
        }

        var containerPorts = ports.Select(p => p[(p.LastIndexOf(':') + 1)..]).Order().ToArray();
        Assert.Equal(expectedContainerPorts.Order().ToArray(), containerPorts);
    }

    [Theory]
    [InlineData("postgres", "POSTGRES_PORT", "5432")]
    [InlineData("rabbitmq", "RABBITMQ_PORT", "5672")]
    [InlineData("rabbitmq", "RABBITMQ_MANAGEMENT_PORT", "15672")]
    public void HostPorts_AreVariablesWithStandardDefaults(string service, string variable, string port)
    {
        var ports = Assert.IsType<YamlSequenceNode>(Service(service)["ports"])
            .Children.Select(n => ((YamlScalarNode)n).Value ?? "").ToArray();

        Assert.Contains($"127.0.0.1:${{{variable}:-{port}}}:{port}", ports);
    }

    [Theory]
    [InlineData("POSTGRES_PORT", "5432")]
    [InlineData("RABBITMQ_PORT", "5672")]
    [InlineData("RABBITMQ_MANAGEMENT_PORT", "15672")]
    public void EnvExample_ListsHostPortsWithDefaults(string variable, string port)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot.Find(), "infra", ".env.example"));

        Assert.Contains($"{variable}={port}", lines);
    }

    [Theory]
    [InlineData("postgres", "POSTGRES_USER")]
    [InlineData("postgres", "POSTGRES_PASSWORD")]
    [InlineData("rabbitmq", "RABBITMQ_DEFAULT_USER")]
    [InlineData("rabbitmq", "RABBITMQ_DEFAULT_PASS")]
    public void Credentials_UseVariableSubstitution(string service, string variable)
    {
        var environment = Assert.IsType<YamlMappingNode>(Service(service)["environment"]);
        var value = Scalar(environment, variable);

        Assert.Matches(@"^\$\{[A-Z_]+(:-[^}]*)?\}$", value);
    }

    [Fact]
    public void Services_UseDeclaredNamedVolumes()
    {
        var declared = Assert.IsType<YamlMappingNode>(Compose["volumes"])
            .Children.Keys.Select(k => ((YamlScalarNode)k).Value).ToHashSet();

        foreach (var (service, mountPath) in new[] { ("postgres", "/var/lib/postgresql/data"), ("rabbitmq", "/var/lib/rabbitmq") })
        {
            var volumes = Assert.IsType<YamlSequenceNode>(Service(service)["volumes"])
                .Children.Select(n => ((YamlScalarNode)n).Value ?? "").ToArray();
            var mount = Assert.Single(volumes, v => v.EndsWith(":" + mountPath, StringComparison.Ordinal));
            var source = mount[..mount.IndexOf(':')];

            Assert.Contains(source, declared);
        }
    }

    [Fact]
    public void RepoRoot_WhenNotFound_ThrowsWithClearMessage()
    {
        var start = Directory.CreateTempSubdirectory("supportpilot-reporoot-").FullName;
        try
        {
            var ex = Assert.Throws<DirectoryNotFoundException>(() => RepoRoot.Find(start));

            Assert.Contains(RepoRoot.MarkerFile, ex.Message);
            Assert.Contains(start, ex.Message);
        }
        finally
        {
            Directory.Delete(start);
        }
    }

    private static YamlMappingNode LoadCompose()
    {
        var path = Path.Combine(RepoRoot.Find(), "infra", "docker-compose.yml");
        using var reader = new StreamReader(path);
        var stream = new YamlStream();
        stream.Load(reader);
        return Assert.IsType<YamlMappingNode>(Assert.Single(stream.Documents).RootNode);
    }

    private static YamlMappingNode Services() => Assert.IsType<YamlMappingNode>(Compose["services"]);

    private static YamlMappingNode Service(string name) => Assert.IsType<YamlMappingNode>(Services()[name]);

    private static string Scalar(YamlMappingNode node, string key) =>
        Assert.IsType<YamlScalarNode>(node[key]).Value ?? "";
}
