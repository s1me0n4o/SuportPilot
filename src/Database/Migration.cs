namespace SupportPilot.Database;

/// <summary>One versioned schema migration: <c>NNNN_name.sql</c>.</summary>
public sealed record Migration(int Version, string Name, string Sql);
