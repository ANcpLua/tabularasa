using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Tabularasa.Data.Tests;

/// <summary>Skips a test class when the connection string for its database engine is not set.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class RequireEnvironmentVariableAttribute : ConditionBaseAttribute
{
    private readonly string _variableName;

    public RequireEnvironmentVariableAttribute(string variableName)
        : base(ConditionMode.Include)
    {
        _variableName = variableName;
        IgnoreMessage = $"Set {variableName} to run these tests against that database.";
    }

    public override string GroupName => nameof(RequireEnvironmentVariableAttribute);

    public override bool IsConditionMet => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(_variableName));
}

/// <summary>One isolated test database per test method, cleaned up when the test ends.</summary>
internal abstract class TestDatabase : IAsyncDisposable
{
    public const string PostgresEnvVar = "TABULARASA_TEST_POSTGRES";
    public const string SqlServerEnvVar = "TABULARASA_TEST_SQLSERVER";

    public abstract SqlDialect Dialect { get; }

    public abstract DbConnectionFactory Factory { get; }

    public abstract DbProviderFactory Provider { get; }

    public abstract string ConnectionString { get; }

    public abstract Type ExpectedDbExceptionType { get; }

    public virtual Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public abstract ValueTask DisposeAsync();
}

internal sealed class SqliteTestDatabase : TestDatabase
{
    private readonly string _tempDir;

    public SqliteTestDatabase()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tabularasa-sqlite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        ConnectionString = $"Data Source={Path.Combine(_tempDir, "test.sqlite")};Pooling=False";
        Factory = new DbConnectionFactory(
            SqliteFactory.Instance,
            ConnectionString,
            SqlDialect.Sqlite,
            static e => e is SqliteException { SqliteExtendedErrorCode: 1555 or 2067 });
    }

    public override SqlDialect Dialect => SqlDialect.Sqlite;

    public override DbConnectionFactory Factory { get; }

    public override DbProviderFactory Provider => SqliteFactory.Instance;

    public override string ConnectionString { get; }

    public override Type ExpectedDbExceptionType => typeof(SqliteException);

    public override ValueTask DisposeAsync()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Each test gets its own PostgreSQL schema so tests run in parallel against one server.</summary>
internal sealed class PostgresTestDatabase : TestDatabase
{
    private readonly string _adminConnectionString;
    private readonly string _schemaName;

    public PostgresTestDatabase()
    {
        _adminConnectionString = Environment.GetEnvironmentVariable(PostgresEnvVar)
            ?? throw new InvalidOperationException($"{PostgresEnvVar} is not set.");
        _schemaName = $"t_{Guid.NewGuid():N}";
        var builder = new NpgsqlConnectionStringBuilder(_adminConnectionString)
        {
            SearchPath = _schemaName,
        };
        ConnectionString = builder.ConnectionString;
        Factory = new DbConnectionFactory(
            NpgsqlFactory.Instance,
            ConnectionString,
            SqlDialect.PostgreSql,
            static e => e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation });
    }

    public override SqlDialect Dialect => SqlDialect.PostgreSql;

    public override DbConnectionFactory Factory { get; }

    public override DbProviderFactory Provider => NpgsqlFactory.Instance;

    public override string ConnectionString { get; }

    public override Type ExpectedDbExceptionType => typeof(PostgresException);

    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var admin = new NpgsqlConnection(_adminConnectionString);
        await admin.OpenAsync(cancellationToken);
        await admin.ExecuteAsync(
            new CommandDefinition($"CREATE SCHEMA {_schemaName}", cancellationToken: cancellationToken));
    }

    public override async ValueTask DisposeAsync()
    {
        await using var admin = new NpgsqlConnection(_adminConnectionString);
        await admin.OpenAsync();
        await admin.ExecuteAsync($"DROP SCHEMA IF EXISTS {_schemaName} CASCADE");
    }
}

/// <summary>Each SQL Server test gets its own database on the configured server and drops it afterwards.</summary>
internal sealed class SqlServerTestDatabase : TestDatabase
{
    private readonly string _adminConnectionString;
    private readonly string _databaseName;

    public SqlServerTestDatabase()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable(SqlServerEnvVar)
            ?? throw new InvalidOperationException($"{SqlServerEnvVar} is not set.");
        _databaseName = $"tabularasa_test_{Guid.NewGuid():N}";
        var adminBuilder = new SqlConnectionStringBuilder(baseConnectionString)
        {
            InitialCatalog = "master",
        };
        _adminConnectionString = adminBuilder.ConnectionString;
        var testBuilder = new SqlConnectionStringBuilder(baseConnectionString)
        {
            InitialCatalog = _databaseName,
        };
        ConnectionString = testBuilder.ConnectionString;
        Factory = new DbConnectionFactory(
            SqlClientFactory.Instance,
            ConnectionString,
            SqlDialect.SqlServer,
            static e => e is SqlException { Number: 2601 or 2627 });
    }

    public override SqlDialect Dialect => SqlDialect.SqlServer;

    public override DbConnectionFactory Factory { get; }

    public override DbProviderFactory Provider => SqlClientFactory.Instance;

    public override string ConnectionString { get; }

    public override Type ExpectedDbExceptionType => typeof(SqlException);

    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var admin = new SqlConnection(_adminConnectionString);
        await admin.OpenAsync(cancellationToken);
        await admin.ExecuteAsync(
            new CommandDefinition($"CREATE DATABASE [{_databaseName}]", cancellationToken: cancellationToken));
    }

    public override async ValueTask DisposeAsync()
    {
        await using var admin = new SqlConnection(_adminConnectionString);
        await admin.OpenAsync();
        await admin.ExecuteAsync($"""
            IF DB_ID(N'{_databaseName}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{_databaseName}];
            END
            """);
    }
}
