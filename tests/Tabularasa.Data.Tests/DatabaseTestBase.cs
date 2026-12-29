namespace Tabularasa.Data.Tests;

/// <summary>
/// A new, empty database for every test. SQLite always runs; PostgreSQL and SQL Server run when their variable in
/// <see cref="TestDatabase" /> holds a connection string.
/// </summary>
public abstract class DatabaseTestBase
{
    public TestContext TestContext { get; set; } = null!;

    internal TestDatabase Database { get; private set; } = null!;

    internal SqlMigrationRunner Runner { get; private set; } = null!;

    protected string TempDir { get; private set; } = null!;

    internal abstract TestDatabase CreateDatabase();

    [TestInitialize]
    public async Task SetUpAsync()
    {
        TempDir = Path.Combine(Path.GetTempPath(), $"tabularasa-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(TempDir);
        Database = CreateDatabase();
        await Database.InitializeAsync(TestContext.CancellationToken);
        Runner = new SqlMigrationRunner(Database.Factory, Database.Dialect);
    }

    [TestCleanup]
    public async Task TearDownAsync()
    {
        if (Database is not null)
        {
            await Database.DisposeAsync();
        }

        if (Directory.Exists(TempDir))
        {
            Directory.Delete(TempDir, recursive: true);
        }
    }

    protected Task MigrateAsync() =>
        Runner.ApplyMigrationsAsync(FindRepoPath("sql", "migrations"), TestContext.CancellationToken);

    internal static string FindRepoPath(params string[] segments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tabularasa.slnx")))
            {
                return Path.Combine([dir.FullName, .. segments]);
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate tabularasa.slnx above test output directory.");
    }
}
