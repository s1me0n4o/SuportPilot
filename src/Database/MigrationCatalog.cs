using System.Reflection;
using System.Text.RegularExpressions;

namespace SupportPilot.Database;

/// <summary>
/// The migrations shipped in this assembly (embedded <c>Migrations/NNNN_name.sql</c> files) and the
/// rules every migration file must follow.
/// </summary>
public static partial class MigrationCatalog
{
    private static readonly Lazy<IReadOnlyList<Migration>> EmbeddedMigrations = new(LoadEmbedded);

    /// <summary>Every embedded migration, ordered by version.</summary>
    public static IReadOnlyList<Migration> Embedded => EmbeddedMigrations.Value;

    /// <summary>
    /// Parses migration files (key: file name, value: SQL). Versions must be unique, start at 1 and
    /// have no gaps; the SQL must not be blank. Returns the migrations ordered by version.
    /// </summary>
    /// <exception cref="InvalidOperationException">A file breaks a rule; the message names the file.</exception>
    public static IReadOnlyList<Migration> Parse(IEnumerable<KeyValuePair<string, string>> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        var parsed = new List<(Migration Migration, string FileName)>();
        foreach (var (fileName, sql) in files)
        {
            var match = FileNamePattern().Match(fileName ?? string.Empty);
            if (!match.Success)
            {
                throw new InvalidOperationException(
                    $"Migration file '{fileName}' must be named NNNN_name.sql (four digits, then lowercase letters, digits or underscores).");
            }

            if (string.IsNullOrWhiteSpace(sql))
            {
                throw new InvalidOperationException($"Migration file '{fileName}' is empty.");
            }

            var version = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            parsed.Add((new Migration(version, match.Groups[2].Value, sql), fileName!));
        }

        parsed.Sort((left, right) => left.Migration.Version.CompareTo(right.Migration.Version));

        for (var index = 0; index < parsed.Count; index++)
        {
            var (migration, fileName) = parsed[index];
            if (index > 0 && parsed[index - 1].Migration.Version == migration.Version)
            {
                throw new InvalidOperationException(
                    $"Migration file '{fileName}' duplicates version {migration.Version} of '{parsed[index - 1].FileName}'.");
            }

            var expected = index + 1;
            if (migration.Version != expected)
            {
                throw new InvalidOperationException(
                    $"Migration file '{fileName}' has version {migration.Version}, expected {expected}: versions must start at 1 and have no gaps.");
            }
        }

        return parsed.Select(item => item.Migration).ToArray();
    }

    private static IReadOnlyList<Migration> LoadEmbedded()
    {
        var assembly = typeof(MigrationCatalog).Assembly;
        var files = assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.Ordinal))
            .Select(name => new KeyValuePair<string, string>(name, ReadResource(assembly, name)));
        return Parse(files);
    }

    private static string ReadResource(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded migration '{name}' could not be read.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"^(\d{4})_([a-z0-9_]+)\.sql$", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();
}
