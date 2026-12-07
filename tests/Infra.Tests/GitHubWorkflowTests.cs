using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace SupportPilot.Infra.Tests;

public class GitHubWorkflowTests
{
    private const string Ci = "ci.yml";
    private const string Evals = "evals.yml";

    private const string EvalRunStep = "Run agent on golden cases";

    private const string LockFile = "python/requirements-ci.txt";
    private const string LockInstall = "python -m pip install --require-hashes -r " + LockFile;

    public static TheoryData<string> WorkflowFiles => new() { Ci, Evals };

    // ---------- Both workflows ----------

    [Theory]
    [MemberData(nameof(WorkflowFiles))]
    public void Workflows_ParseAndHaveJobs(string file)
    {
        var workflow = Workflow.Load(PathOf(file));

        Assert.False(string.IsNullOrWhiteSpace(Workflow.Scalar(workflow, "name")), $"{file} has no 'name'.");
        Assert.NotEmpty(Workflow.Jobs(workflow).Children);
    }

    [Theory]
    [MemberData(nameof(WorkflowFiles))]
    public void Workflows_HaveReadOnlyContentsPermission(string file)
    {
        var permissions = Assert.IsType<YamlMappingNode>(Workflow.Load(PathOf(file))["permissions"]);

        var entries = permissions.Children.ToDictionary(e => ((YamlScalarNode)e.Key).Value ?? "", e => ((YamlScalarNode)e.Value).Value ?? "");
        Assert.Equal(new Dictionary<string, string> { ["contents"] = "read" }, entries);
    }

    [Theory]
    [MemberData(nameof(WorkflowFiles))]
    public void Workflows_JobsHaveTimeouts(string file)
    {
        foreach (var (name, job) in JobsOf(file))
        {
            var timeout = Workflow.Scalar(job, "timeout-minutes");
            Assert.True(int.TryParse(timeout, out var minutes) && minutes > 0, $"{file}: job '{name}' has no positive timeout-minutes.");
        }
    }

    [Theory]
    [MemberData(nameof(WorkflowFiles))]
    public void Workflows_CheckoutDoesNotPersistCredentials(string file)
    {
        var checkouts = AllSteps(file).Where(s => Workflow.Uses(s).StartsWith("actions/checkout@", StringComparison.Ordinal)).ToArray();

        Assert.NotEmpty(checkouts);
        foreach (var step in checkouts)
        {
            Assert.Equal("false", Workflow.Scalar(Workflow.With(step), "persist-credentials"));
        }
    }

    [Theory]
    [MemberData(nameof(WorkflowFiles))]
    public void Workflows_ActionsArePinnedToCommitSha(string file)
    {
        var uses = AllSteps(file).Select(Workflow.Uses).Where(u => u.Length > 0).ToArray();

        Assert.NotEmpty(uses);
        foreach (var action in uses)
        {
            Assert.True(Workflow.IsPinnedToCommitSha(action), $"{file}: '{action}' is not pinned to a 40-hex commit SHA.");
        }
    }

    [Theory]
    [InlineData("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", true)]
    [InlineData("actions/checkout@v4", false)]
    [InlineData("actions/checkout@v4.2.2", false)]
    [InlineData("actions/checkout@main", false)]
    [InlineData("actions/checkout@3d3c42e", false)]
    [InlineData("actions/checkout@3D3C42E5AAC5BA805825DA76410C181273BA90B1", false)]
    [InlineData("actions/checkout", false)]
    public void PinCheck_AcceptsOnlyFullCommitSha(string uses, bool expected)
    {
        Assert.Equal(expected, Workflow.IsPinnedToCommitSha(uses));
    }

    [Theory]
    [MemberData(nameof(WorkflowFiles))]
    public void Workflows_InstallPythonPackagesOnlyFromTheHashedLock(string file)
    {
        var workflow = Workflow.Load(PathOf(file));

        Assert.Empty(Workflow.PipInstallsOutsideLock(workflow, LockFile));
        Assert.Contains(AllSteps(file), s => Workflow.Run(s).Trim() == LockInstall);
    }

    [Fact]
    public void PipInstallCheck_FlagsInstallsThatBypassTheHashedLock()
    {
        var workflow = Workflow.Parse("""
            name: Bad
            on: workflow_dispatch
            jobs:
              j:
                runs-on: ubuntu-latest
                steps:
                  - run: python -m pip install "./python/rag[test]"
                  - run: pip install -r python/requirements-ci.txt
                  - run: pip3 install --require-hashes -r other.txt
                  - run: python -m pip install --require-hashes -r python/requirements-ci.txt requests
                  - run: |
                      echo start
                      python -m pip install \
                        pytest
                  - run: uv pip install pytest
                  - run: python -m pip install --require-hashes -r python/requirements-ci.txt
            """);

        var flagged = Workflow.PipInstallsOutsideLock(workflow, LockFile);

        Assert.Equal(
            new[] { "jobs.j.steps[0].run", "jobs.j.steps[1].run", "jobs.j.steps[2].run", "jobs.j.steps[3].run", "jobs.j.steps[4].run", "jobs.j.steps[5].run" },
            flagged.Select(f => f.Path).ToArray());
    }

    [Fact]
    public void PipInstallCheck_AcceptsTheHashedLockInstall()
    {
        var workflow = Workflow.Parse("""
            name: Good
            on: workflow_dispatch
            jobs:
              j:
                runs-on: ubuntu-latest
                steps:
                  - run: |
                      python -m pip install --require-hashes \
                        -r python/requirements-ci.txt
                  - run: echo "pip install is mentioned in a message, not run"
            """);

        Assert.Empty(Workflow.PipInstallsOutsideLock(workflow, LockFile));
    }

    [Fact]
    public void Lock_PinsEveryPackageToAnExactVersionWithHashes()
    {
        var path = Path.Combine(RepoRoot.Find(), LockFile);
        Assert.True(File.Exists(path), $"Lock file not found: {path}");

        var lockText = File.ReadAllText(path);

        Assert.Empty(PythonLock.Problems(lockText));
        Assert.NotEmpty(PythonLock.Packages(lockText));
    }

    [Fact]
    public void Lock_CoversEveryDeclaredPythonDependency()
    {
        var root = RepoRoot.Find();
        var locked = PythonLock.Packages(File.ReadAllText(Path.Combine(root, LockFile)));

        var declared = new[] { "rag", "evals" }
            .SelectMany(pkg => PythonLock.DeclaredDependencies(File.ReadAllText(Path.Combine(root, "python", pkg, "pyproject.toml"))))
            .Distinct()
            .ToArray();

        Assert.Contains("pytest", declared);
        Assert.Contains("psycopg", declared);
        foreach (var name in declared)
        {
            Assert.True(locked.Contains(name), $"{LockFile} does not pin '{name}', declared in a python/*/pyproject.toml.");
        }
    }

    [Fact]
    public void LockCheck_FlagsUnpinnedOrUnhashedRequirements()
    {
        var lockText = """
            good==1.0 \
                --hash=sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
            ranged>=1.0 \
                --hash=sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb
            nohash==2.0
                # via good
            bare
            -e ./python/rag
            ./python/evals
            --extra-index-url https://example.invalid/simple
            """;

        var problems = PythonLock.Problems(lockText);

        Assert.Equal(
            new[] { "ranged>=1.0", "nohash==2.0", "bare", "-e ./python/rag", "./python/evals", "--extra-index-url https://example.invalid/simple" },
            problems);
    }

    [Fact]
    public void Load_MissingWorkflow_FailsWithMessageNamingThePath()
    {
        var path = Path.Combine(RepoRoot.Find(), ".github", "workflows", "does-not-exist.yml");

        var error = Assert.ThrowsAny<Exception>(() => Workflow.Load(path));

        Assert.Contains(path, error.Message);
    }

    // ---------- ci.yml ----------

    [Fact]
    public void CiWorkflow_TriggersOnPullRequestOnly()
    {
        Assert.Equal(new[] { "pull_request" }, Workflow.Triggers(Workflow.Load(PathOf(Ci))));
        Assert.DoesNotContain("pull_request_target", File.ReadAllText(PathOf(Ci)));
    }

    [Fact]
    public void CiWorkflow_RunsFactoryChecks_AfterToolchainAndDependencies()
    {
        var steps = AllSteps(Ci).ToList();

        var dotnet = steps.FindIndex(s => Workflow.Uses(s).StartsWith("actions/setup-dotnet@", StringComparison.Ordinal));
        var python = steps.FindIndex(s => Workflow.Uses(s).StartsWith("actions/setup-python@", StringComparison.Ordinal));
        var install = steps.FindIndex(s => Workflow.Run(s).Trim() == LockInstall);
        var checks = steps.FindIndex(s => Workflow.Run(s).Trim() == "bash factory/checks.sh .");

        Assert.True(dotnet >= 0, "ci.yml has no actions/setup-dotnet step.");
        Assert.True(python >= 0, "ci.yml has no actions/setup-python step.");
        Assert.True(install >= 0, $"ci.yml has no step that runs '{LockInstall}'.");
        Assert.True(checks >= 0, "ci.yml has no step that runs 'bash factory/checks.sh .'.");
        Assert.Equal("9.0.x", Workflow.Scalar(Workflow.With(steps[dotnet]), "dotnet-version"));
        Assert.Equal("3.12", Workflow.Scalar(Workflow.With(steps[python]), "python-version"));
        Assert.True(dotnet < checks && python < checks && install < checks, "The checks step must run after the toolchain and dependency steps.");
        Assert.True(python < install, "Python dependencies must be installed after Python is set up.");
    }

    [Fact]
    public void CiWorkflow_UsesNoSecrets()
    {
        Assert.DoesNotContain("secrets.", File.ReadAllText(PathOf(Ci)));
        Assert.Empty(Workflow.SecretsOutsideStepEnv(Workflow.Load(PathOf(Ci))));
    }

    // ---------- evals.yml ----------

    [Fact]
    public void EvalsWorkflow_TriggersOnManualDispatchOnly()
    {
        var workflow = Workflow.Load(PathOf(Evals));

        Assert.Equal(new[] { "workflow_dispatch" }, Workflow.Triggers(workflow));
        var dispatch = ((YamlMappingNode)workflow["on"])["workflow_dispatch"];
        Assert.False(dispatch is YamlMappingNode m && m.Children.ContainsKey(new YamlScalarNode("inputs")), "workflow_dispatch must take no inputs.");
    }

    [Fact]
    public void EvalsWorkflow_SecretsOnlyInStepEnv()
    {
        var workflow = Workflow.Load(PathOf(Evals));

        Assert.Empty(Workflow.SecretsOutsideStepEnv(workflow));
        Assert.NotEmpty(SecretMappings(AllSteps(Evals)));
    }

    [Fact]
    public void EvalsWorkflow_ReferencesOnlyKnownSecrets()
    {
        var names = Regex.Matches(File.ReadAllText(PathOf(Evals)), @"secrets\.([A-Za-z0-9_]+)")
            .Select(m => m.Groups[1].Value).Distinct().Order().ToArray();

        Assert.Equal(new[] { "ANTHROPIC_API_KEY", "VOYAGE_API_KEY" }, names);
    }

    [Fact]
    public void EvalsWorkflow_SecretsReachOnlyTheStepsThatNeedThem()
    {
        var mappings = SecretMappings(AllSteps(Evals));

        Assert.Equal(
            new[] { ("Check secrets", "ANTHROPIC_API_KEY"), (EvalRunStep, "Model__ApiKey") },
            mappings.Where(m => m.Secret == "ANTHROPIC_API_KEY").Select(m => (m.Step, m.EnvKey)).ToArray());
        Assert.Equal(
            new[] { ("Check secrets", "VOYAGE_API_KEY"), ("Ingest policies", "VOYAGE_API_KEY"), ("Start RAG service", "VOYAGE_API_KEY") },
            mappings.Where(m => m.Secret == "VOYAGE_API_KEY").Select(m => (m.Step, m.EnvKey)).ToArray());

        var evalRun = AllSteps(Evals).Single(s => Workflow.Scalar(s, "name") == EvalRunStep);
        Assert.Contains("eval-run", Workflow.Run(evalRun));
    }

    [Fact]
    public void EvalsWorkflow_StepsRunInOrder()
    {
        var steps = AllSteps(Evals).ToList();

        int Index(string what, Func<YamlMappingNode, bool> match)
        {
            var index = steps.FindIndex(s => match(s));
            Assert.True(index >= 0, $"evals.yml has no step that {what}.");
            return index;
        }

        var order = new[]
        {
            Index("is named 'Check secrets'", s => Workflow.Scalar(s, "name") == "Check secrets"),
            Index("starts Postgres", s => Workflow.Run(s).Contains("docker compose -f infra/docker-compose.yml up -d --wait postgres")),
            Index("builds the solution", s => Workflow.Run(s).Contains("dotnet build")),
            Index("applies migrations", s => Workflow.Run(s).Contains("--project src/Gateway") && Workflow.Run(s).Contains("-- migrate")),
            Index("ingests policies", s => Workflow.Run(s).Contains("python -m rag.ingest")),
            Index("starts the RAG service", s => Workflow.Run(s).Contains("python -m rag.api")),
            Index("runs eval-run", s => Workflow.Run(s).Contains("eval-run")),
            Index("scores the transcripts", s => Workflow.Run(s).Contains("python -m evals.report")),
        };

        Assert.Equal(order.Order().ToArray(), order);
        Assert.Equal(order.Length, order.Distinct().Count());

        var firstSecretStep = steps.FindIndex(s => Workflow.Env(s).Children.Values.Any(v => ((YamlScalarNode)v).Value?.Contains("secrets.") == true));
        Assert.Equal(order[0], firstSecretStep);
    }

    [Fact]
    public void EvalsWorkflow_RagTokenIsMaskedAndPassedThroughEnv()
    {
        var steps = AllSteps(Evals).ToList();

        var tokenStep = Assert.Single(steps, s => Workflow.Run(s).Contains("RAG_SERVICE_TOKEN=") && Workflow.Run(s).Contains("GITHUB_ENV"));
        var lines = Workflow.Run(tokenStep).Split('\n');
        var mask = Array.FindIndex(lines, l => l.Contains("::add-mask::"));
        var write = Array.FindIndex(lines, l => l.Contains("RAG_SERVICE_TOKEN=") && l.Contains("GITHUB_ENV"));
        Assert.True(mask >= 0 && mask < write, "The token must be masked before it is written to $GITHUB_ENV.");

        var evalRun = steps.Single(s => Workflow.Run(s).Contains("eval-run"));
        Assert.Equal("${{ env.RAG_SERVICE_TOKEN }}", Workflow.Scalar(Workflow.Env(evalRun), "Retrieval__ServiceToken"));
        Assert.DoesNotContain("RAG_SERVICE_TOKEN", Workflow.Run(evalRun));
        Assert.DoesNotContain("ServiceToken", Workflow.Run(evalRun));
        Assert.DoesNotContain("ApiKey", Workflow.Run(evalRun));
    }

    [Fact]
    public void EvalsWorkflow_JobEnvGivesTheMcpServerTheDevMarketplaceConnection()
    {
        var job = Assert.IsType<YamlMappingNode>(Workflow.Jobs(Workflow.Load(PathOf(Evals)))["evals"]);
        var env = Workflow.Env(job);

        // The non-secret compose dev string, the same as the worker's own: allowed because the job runs in Development.
        var marketplace = Workflow.Scalar(env, "McpServer__MarketplaceConnectionString");
        Assert.Equal(Workflow.Scalar(env, "ConnectionStrings__Postgres"), marketplace);
        Assert.Equal("Host=127.0.0.1;Port=5432;Database=supportpilot;Username=supportpilot;Password=supportpilot", marketplace);
        Assert.Equal("Development", Workflow.Scalar(env, "DOTNET_ENVIRONMENT"));
        Assert.DoesNotContain("secrets.", marketplace, StringComparison.Ordinal);
        Assert.DoesNotContain(env.Children.Values, value => ((YamlScalarNode)value).Value?.Contains("secrets.", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void EvalsWorkflow_UploadsResultsEvenOnFailure()
    {
        var upload = Assert.Single(AllSteps(Evals), s => Workflow.Uses(s).StartsWith("actions/upload-artifact@", StringComparison.Ordinal));

        Assert.Equal("always()", Workflow.Scalar(upload, "if"));
        var paths = Workflow.Scalar(Workflow.With(upload), "path").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("python/evals/out.jsonl", paths);
        Assert.Contains("python/evals/report.json", paths);
        Assert.DoesNotContain(paths, p => p.EndsWith(".log", StringComparison.Ordinal));
    }

    // ---------- Secret location helper ----------

    [Fact]
    public void SecretLocationCheck_FlagsSecretsInRunWithAndJobOrWorkflowEnv()
    {
        var workflow = Workflow.Parse("""
            name: Bad
            on: workflow_dispatch
            env:
              TOP: ${{ secrets.X }}
            jobs:
              j:
                runs-on: ubuntu-latest
                env:
                  JOB: ${{ secrets.X }}
                steps:
                  - name: Inline
                    run: echo ${{ secrets.X }}
                  - name: With
                    uses: some/action@3d3c42e5aac5ba805825da76410c181273ba90b1
                    with:
                      token: ${{ secrets.X }}
                  - name: Fine
                    env:
                      X: ${{ secrets.X }}
                    run: echo ok
            """);

        var flagged = Workflow.SecretsOutsideStepEnv(workflow);

        Assert.Equal(
            new[] { "env.TOP", "jobs.j.env.JOB", "jobs.j.steps[0].run", "jobs.j.steps[1].with.token" },
            flagged.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void SecretLocationCheck_AcceptsSecretsInStepEnvOnly()
    {
        var workflow = Workflow.Parse("""
            name: Good
            on: workflow_dispatch
            jobs:
              j:
                runs-on: ubuntu-latest
                steps:
                  - env:
                      X: ${{ secrets.X }}
                    run: echo ok
            """);

        Assert.Empty(Workflow.SecretsOutsideStepEnv(workflow));
    }

    // ---------- Helpers ----------

    private static string PathOf(string file) => Path.Combine(RepoRoot.Find(), ".github", "workflows", file);

    private static IEnumerable<(string Name, YamlMappingNode Job)> JobsOf(string file) =>
        Workflow.Jobs(Workflow.Load(PathOf(file))).Children
            .Select(e => (((YamlScalarNode)e.Key).Value ?? "", Assert.IsType<YamlMappingNode>(e.Value)));

    private static IEnumerable<YamlMappingNode> AllSteps(string file) => JobsOf(file).SelectMany(j => Workflow.Steps(j.Job));

    private static List<(string Step, string EnvKey, string Secret)> SecretMappings(IEnumerable<YamlMappingNode> steps) =>
        steps.SelectMany(step => Workflow.Env(step).Children
                .Select(e => (Key: ((YamlScalarNode)e.Key).Value ?? "", Value: ((YamlScalarNode)e.Value).Value ?? ""))
                .SelectMany(e => Regex.Matches(e.Value, @"secrets\.([A-Za-z0-9_]+)")
                    .Select(m => (Workflow.Scalar(step, "name"), e.Key, m.Groups[1].Value))))
            .ToList();
}

/// <summary>Small readers over a GitHub Actions workflow parsed with the YamlDotNet representation model.</summary>
internal static class Workflow
{
    private static readonly Regex PinnedToSha = new("^[^@\\s]+@[0-9a-f]{40}$", RegexOptions.CultureInvariant);
    private static readonly Regex SecretReference = new(@"secrets\.", RegexOptions.CultureInvariant);

    // A command that starts with pip/pip3, python -m pip or uv pip, followed by install (not text inside quotes).
    private static readonly Regex PipInstall = new(
        @"^\s*(?:(?:python3?|py)\s+-m\s+pip|pip3?|uv\s+pip)\s+install(?<args>(?:\s.*)?)$", RegexOptions.CultureInvariant);

    public static YamlMappingNode Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Workflow file not found: {path}", path);
        }

        return Parse(File.ReadAllText(path));
    }

    public static YamlMappingNode Parse(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return Assert.IsType<YamlMappingNode>(stream.Documents[0].RootNode);
    }

    /// <summary>The trigger names under the <c>on</c> key (scalar, list or mapping form).</summary>
    public static string[] Triggers(YamlMappingNode workflow) => workflow["on"] switch
    {
        YamlScalarNode scalar => [scalar.Value ?? ""],
        YamlSequenceNode sequence => sequence.Children.Select(n => ((YamlScalarNode)n).Value ?? "").ToArray(),
        YamlMappingNode mapping => mapping.Children.Keys.Select(k => ((YamlScalarNode)k).Value ?? "").ToArray(),
        _ => [],
    };

    public static YamlMappingNode Jobs(YamlMappingNode workflow) => Assert.IsType<YamlMappingNode>(workflow["jobs"]);

    public static IEnumerable<YamlMappingNode> Steps(YamlMappingNode job) =>
        Assert.IsType<YamlSequenceNode>(job["steps"]).Children.Select(Assert.IsType<YamlMappingNode>);

    public static string Run(YamlMappingNode step) => Scalar(step, "run");

    public static string Uses(YamlMappingNode step) => Scalar(step, "uses");

    public static YamlMappingNode Env(YamlMappingNode node) => Mapping(node, "env");

    public static YamlMappingNode With(YamlMappingNode step) => Mapping(step, "with");

    /// <summary>The scalar value of <paramref name="key"/>, or an empty string when it is missing.</summary>
    public static string Scalar(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) && value is YamlScalarNode scalar ? scalar.Value ?? "" : "";

    /// <summary>True only for <c>owner/repo[/path]@&lt;40 lowercase hex&gt;</c>: a tag, branch or short SHA is rejected.</summary>
    public static bool IsPinnedToCommitSha(string uses) => PinnedToSha.IsMatch(uses);

    /// <summary>
    /// The paths of every value that references <c>secrets.</c> anywhere except a step-level <c>env</c>
    /// (<c>jobs.&lt;job&gt;.steps[i].env.&lt;key&gt;</c>).
    /// </summary>
    public static List<string> SecretsOutsideStepEnv(YamlMappingNode workflow)
    {
        var flagged = new List<string>();
        Walk(workflow, [], flagged);
        return flagged;
    }

    /// <summary>
    /// Every <c>pip install</c> command in a step's <c>run</c> that is not exactly
    /// <c>pip install --require-hashes -r &lt;lockFile&gt;</c> (line continuations joined), with the step path.
    /// </summary>
    public static List<(string Path, string Command)> PipInstallsOutsideLock(YamlMappingNode workflow, string lockFile)
    {
        var flagged = new List<(string, string)>();
        foreach (var (jobName, job) in Jobs(workflow).Children.Select(e => (((YamlScalarNode)e.Key).Value ?? "", (YamlMappingNode)e.Value)))
        {
            var steps = Steps(job).ToArray();
            for (var i = 0; i < steps.Length; i++)
            {
                var commands = Run(steps[i]).Replace("\\\n", " ", StringComparison.Ordinal).Split('\n');
                foreach (var command in commands)
                {
                    var match = PipInstall.Match(command);
                    if (!match.Success)
                    {
                        continue;
                    }

                    var args = match.Groups["args"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(a => a != "--require-hashes").ToArray();
                    var usesLock = match.Groups["args"].Value.Contains("--require-hashes", StringComparison.Ordinal) && args is ["-r", var file] && file == lockFile;
                    if (!usesLock)
                    {
                        flagged.Add(($"jobs.{jobName}.steps[{i}].run", command.Trim()));
                    }
                }
            }
        }

        return flagged;
    }

    private static void Walk(YamlNode node, List<string> path, List<string> flagged)
    {
        switch (node)
        {
            case YamlScalarNode scalar when scalar.Value is not null && SecretReference.IsMatch(scalar.Value):
                if (!IsStepEnv(path))
                {
                    flagged.Add(Format(path));
                }

                break;
            case YamlMappingNode mapping:
                foreach (var (key, value) in mapping.Children)
                {
                    Walk(key, path, flagged);
                    Walk(value, [.. path, ((YamlScalarNode)key).Value ?? ""], flagged);
                }

                break;
            case YamlSequenceNode sequence:
                for (var i = 0; i < sequence.Children.Count; i++)
                {
                    Walk(sequence.Children[i], [.. path, $"[{i}]"], flagged);
                }

                break;
        }
    }

    private static bool IsStepEnv(List<string> path) =>
        path is ["jobs", _, "steps", var index, "env", _] && index.StartsWith('[');

    private static string Format(List<string> path) => string.Join('.', path).Replace(".[", "[", StringComparison.Ordinal);

    private static YamlMappingNode Mapping(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) && value is YamlMappingNode mapping ? mapping : new YamlMappingNode();
}

/// <summary>Reads a pip requirements lock made with <c>--generate-hashes</c> and the pyproject.toml dependency lists.</summary>
internal static class PythonLock
{
    private static readonly Regex Pinned = new(@"^(?<name>[A-Za-z0-9][A-Za-z0-9._-]*)==[^\s;\\]+", RegexOptions.CultureInvariant);
    private static readonly Regex Hash = new(@"^--hash=sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex DependencyList = new(@"^\s*(?:dependencies|test)\s*=\s*\[(?<items>[^\]]*)\]", RegexOptions.CultureInvariant | RegexOptions.Multiline);
    private static readonly Regex Quoted = new("\"(?<name>[A-Za-z0-9][A-Za-z0-9._-]*)", RegexOptions.CultureInvariant);

    /// <summary>
    /// Every requirement in the lock that is not <c>name==version</c> followed by at least one sha256 hash,
    /// and every option or path line (an index URL, an editable or a local path would bypass the pins).
    /// </summary>
    public static List<string> Problems(string lockText)
    {
        var problems = new List<string>();
        foreach (var (requirement, hashes) in Requirements(lockText))
        {
            if (!Pinned.IsMatch(requirement) || hashes.Count == 0 || !hashes.All(h => Hash.IsMatch(h)))
            {
                problems.Add(requirement);
            }
        }

        return problems;
    }

    /// <summary>The normalised names of the packages pinned with <c>==</c>.</summary>
    public static HashSet<string> Packages(string lockText) =>
        Requirements(lockText).Select(r => Pinned.Match(r.Requirement)).Where(m => m.Success)
            .Select(m => Normalise(m.Groups["name"].Value)).ToHashSet();

    /// <summary>The normalised names in a pyproject.toml's <c>dependencies</c> and <c>test</c> extra lists.</summary>
    public static IEnumerable<string> DeclaredDependencies(string pyproject) =>
        DependencyList.Matches(pyproject).SelectMany(m => Quoted.Matches(m.Groups["items"].Value))
            .Select(m => Normalise(m.Groups["name"].Value));

    private static string Normalise(string name) => Regex.Replace(name, "[-_.]+", "-").ToLowerInvariant();

    /// <summary>Each requirement line (comments dropped, continuations joined) with its <c>--hash</c> options.</summary>
    private static IEnumerable<(string Requirement, List<string> Hashes)> Requirements(string lockText)
    {
        var joined = lockText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\\\n", " ", StringComparison.Ordinal);
        foreach (var raw in joined.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var hashes = parts.Where(p => p.StartsWith("--hash=", StringComparison.Ordinal)).ToList();
            var requirement = string.Join(' ', parts.Where(p => !p.StartsWith("--hash=", StringComparison.Ordinal)));
            yield return (requirement, hashes);
        }
    }
}
