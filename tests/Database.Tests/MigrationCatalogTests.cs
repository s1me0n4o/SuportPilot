namespace SupportPilot.Database.Tests;

public class MigrationCatalogTests
{
    // The DDL PostgresTicketStore ran at runtime in job 004, copied verbatim.
    private const string Job004SchemaSql = """
        CREATE TABLE IF NOT EXISTS tickets (
            id           uuid        PRIMARY KEY,
            tenant_id    text        NOT NULL,
            requester_id text        NOT NULL,
            subject      text        NOT NULL,
            body         text        NOT NULL,
            status       text        NOT NULL,
            created_at   timestamptz NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_tickets_tenant_id ON tickets (tenant_id);
        """;

    [Fact]
    public void Embedded_FirstMigrationCreatesTicketsIdempotently()
    {
        var first = MigrationCatalog.Embedded[0];

        Assert.Equal(1, first.Version);
        Assert.Equal("create_tickets", first.Name);
        Assert.Equal(Normalize(Job004SchemaSql), Normalize(first.Sql));
        Assert.Contains("CREATE TABLE IF NOT EXISTS tickets", first.Sql);
        Assert.Contains("CREATE INDEX IF NOT EXISTS ix_tickets_tenant_id", first.Sql);
    }

    [Fact]
    public void Embedded_IsAValidCatalog()
    {
        var embedded = MigrationCatalog.Embedded;

        Assert.Equal([1, 2, 3], embedded.Select(migration => migration.Version));
    }

    [Fact]
    public void Embedded_SecondMigrationAddsAnswerColumns()
    {
        var second = MigrationCatalog.Embedded[1];

        Assert.Equal(2, second.Version);
        Assert.Equal("add_ticket_answer", second.Name);
        Assert.Equal(
            Normalize("""
                ALTER TABLE tickets ADD COLUMN IF NOT EXISTS answer text NULL;
                ALTER TABLE tickets ADD COLUMN IF NOT EXISTS answered_at timestamptz NULL;
                """),
            Normalize(second.Sql));
    }

    [Fact]
    public void Embedded_ThirdMigrationCreatesPolicyChunks()
    {
        var third = MigrationCatalog.Embedded[2];

        Assert.Equal(3, third.Version);
        Assert.Equal("create_policy_chunks", third.Name);
        Assert.Contains("CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;", third.Sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS policy_chunks", third.Sql);
        Assert.Contains("embedding       public.vector(1024) NOT NULL", third.Sql);
        Assert.Contains("PRIMARY KEY (tenant_id, document_id, chunk_index)", third.Sql);
        Assert.Equal(
            Normalize("""
                CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;
                CREATE TABLE IF NOT EXISTS policy_chunks (
                    tenant_id       text         NOT NULL,
                    document_id     text         NOT NULL,
                    chunk_index     integer      NOT NULL,
                    title           text         NOT NULL,
                    section         text         NOT NULL,
                    source_path     text         NOT NULL,
                    content         text         NOT NULL,
                    embedding       public.vector(1024) NOT NULL,
                    embedding_model text         NOT NULL,
                    ingested_at     timestamptz  NOT NULL,
                    PRIMARY KEY (tenant_id, document_id, chunk_index)
                );
                """),
            Normalize(third.Sql));
    }

    [Fact]
    public void Parse_OrdersByVersion()
    {
        var migrations = MigrationCatalog.Parse(
        [
            File("0003_third.sql", "SELECT 3"),
            File("0001_first.sql", "SELECT 1"),
            File("0002_second_2.sql", "SELECT 2"),
        ]);

        Assert.Equal(
            [new Migration(1, "first", "SELECT 1"), new Migration(2, "second_2", "SELECT 2"), new Migration(3, "third", "SELECT 3")],
            migrations);
    }

    [Fact]
    public void Parse_NoFiles_ReturnsEmpty()
    {
        Assert.Empty(MigrationCatalog.Parse([]));
    }

    public static TheoryData<string[], string> InvalidCatalogs => new()
    {
        { ["1_x.sql"], "1_x.sql" },
        { ["0001-x.sql"], "0001-x.sql" },
        { ["0001_X.sql"], "0001_X.sql" },
        { ["abcd_x.sql"], "abcd_x.sql" },
        { ["0001_x.txt"], "0001_x.txt" },
        { ["0001_.sql"], "0001_.sql" },
        { ["0001_a.sql", "0001_b.sql"], "0001_b.sql" },
        { ["0001_a.sql", "0003_c.sql"], "0003_c.sql" },
        { ["0002_b.sql"], "0002_b.sql" },
    };

    [Theory]
    [MemberData(nameof(InvalidCatalogs))]
    public void Parse_Invalid_Throws(string[] fileNames, string offendingFile)
    {
        var files = fileNames.Select(name => File(name, "SELECT 1"));

        var exception = Assert.Throws<InvalidOperationException>(() => MigrationCatalog.Parse(files));

        Assert.Contains($"'{offendingFile}'", exception.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n\t")]
    public void Parse_EmptySql_Throws(string sql)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            MigrationCatalog.Parse([File("0001_a.sql", "SELECT 1"), File("0002_empty.sql", sql)]));

        Assert.Contains("'0002_empty.sql'", exception.Message);
    }

    private static KeyValuePair<string, string> File(string name, string sql) => new(name, sql);

    private static string Normalize(string sql) => sql.Replace("\r\n", "\n").Trim();
}
