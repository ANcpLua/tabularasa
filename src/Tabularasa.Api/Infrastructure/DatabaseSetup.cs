using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;
using Tabularasa.Data;

namespace Tabularasa.Api.Infrastructure;

/// <summary>The configuration section "Database".</summary>
public sealed class DatabaseOptions
{
    public SqlDialect Dialect { get; init; } = SqlDialect.Sqlite;

    public string ConnectionString { get; init; } = "";

    /// <summary>Runs sql/migrations at the start. On for development; elsewhere a person starts them.</summary>
    public bool MigrateAtStart { get; init; }

    /// <summary>Fills in the made-up data of sql/seed at the start.</summary>
    public bool SeedAtStart { get; init; }
}

internal static class DatabaseSetup
{
    public static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("Database").Get<DatabaseOptions>() ?? new DatabaseOptions();
        services.AddSingleton(options);
        services.AddSingleton<IDbConnectionFactory>(_ => CreateFactory(options));
        return services;
    }

    /// <summary>A new database is one more line here.</summary>
    public static DbConnectionFactory CreateFactory(DatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            throw new InvalidOperationException("Database:ConnectionString is empty. Set it in the user secrets or the environment.");
        }

        return options.Dialect switch
        {
            SqlDialect.Sqlite => new DbConnectionFactory(
                SqliteFactory.Instance, options.ConnectionString, options.Dialect,
                static e => e is SqliteException { SqliteExtendedErrorCode: 1555 or 2067 }),
            SqlDialect.SqlServer => new DbConnectionFactory(
                SqlClientFactory.Instance, options.ConnectionString, options.Dialect,
                static e => e is SqlException { Number: 2601 or 2627 }),
            SqlDialect.PostgreSql => new DbConnectionFactory(
                NpgsqlFactory.Instance, options.ConnectionString, options.Dialect,
                static e => e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }),
            _ => throw new InvalidOperationException($"Unsupported Database:Dialect '{options.Dialect}'."),
        };
    }

    public static async Task PrepareDatabaseAsync(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<DatabaseOptions>();
        if (!options.MigrateAtStart)
        {
            return;
        }

        var runner = new SqlMigrationRunner(app.Services.GetRequiredService<IDbConnectionFactory>(), options.Dialect);
        await runner.ApplyMigrationsAsync(Path.Combine(AppContext.BaseDirectory, "sql", "migrations"));
        if (options.SeedAtStart)
        {
            await runner.ApplySeedScriptsAsync(Path.Combine(AppContext.BaseDirectory, "sql", "seed"));
        }
    }
}
