namespace SupportPilot.McpServer.Tests;

/// <summary>
/// Finds the repo root (the directory with SupportPilot.sln) from the test output folder,
/// the same way AgentWorker.Tests does.
/// </summary>
public static class RepoRoot
{
    public const string MarkerFile = "SupportPilot.sln";

    public static string Find()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, MarkerFile)))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not find the repo root: no directory from '{AppContext.BaseDirectory}' upwards contains {MarkerFile}.");
    }
}
