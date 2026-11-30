namespace SupportPilot.Infra.Tests;

public static class RepoRoot
{
    public const string MarkerFile = "SupportPilot.sln";

    public static string Find() => Find(AppContext.BaseDirectory);

    public static string Find(string startDirectory)
    {
        for (var dir = new DirectoryInfo(startDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, MarkerFile)))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not find the repo root: no directory from '{startDirectory}' upwards contains {MarkerFile}.");
    }
}
