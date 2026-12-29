using System.Data.Common;
using System.Reflection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using Tabularasa.Data;

namespace Tabularasa.Api.Infrastructure;

/// <summary>The configuration section "Database".</summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    public string Dialect { get; init; } = nameof(SqlDialect.Sqlite);

    public string ConnectionString { get; init; } = "";

    /// <summary>Runs sql/migrations at the start. On for development; elsewhere a person starts them.</summary>
    public bool MigrateAtStart { get; init; }

    /// <summary>Fills in the made-up data of sql/seed at the start. Allowed in Development only.</summary>
    public bool SeedAtStart { get; init; }

    public SqlDialect ParsedDialect => DatabaseSetup.TryParseDialect(Dialect, out var dialect)
        ? dialect
        : throw new InvalidOperationException($"Unsupported Database:Dialect '{Dialect}'.");
}

internal static class DatabaseSetup
{
    private static readonly HealthResponse s_healthyResponse = new("Healthy");

    public static bool IsOpenApiGeneration() =>
        Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";

    public static IServiceCollection AddDatabase(this IServiceCollection services)
    {
        var options = services.AddOptions<DatabaseOptions>()
            .BindConfiguration(DatabaseOptions.SectionName);
        services.AddSingleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>();

        // The build starts this program to write openapi/tabularasa.json without a database configured.
        if (!IsOpenApiGeneration())
        {
            options.ValidateOnStart();
        }

        services.AddSingleton<IDbConnectionFactory>(
            static sp => CreateFactory(sp.GetRequiredService<IOptions<DatabaseOptions>>().Value));
        services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>("database", timeout: TimeSpan.FromSeconds(5));

        return services;
    }

    public static bool TryParseDialect(string? value, out SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(value) || int.TryParse(value, out _))
        {
            dialect = default;
            return false;
        }

        return Enum.TryParse(value.Trim(), ignoreCase: true, out dialect) && Enum.IsDefined(dialect);
    }

    /// <summary>A new database is one more line here.</summary>
    public static DbConnectionFactory CreateFactory(DatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dialect = options.ParsedDialect;

        return dialect switch
        {
            SqlDialect.Sqlite => new DbConnectionFactory(
                SqliteFactory.Instance, options.ConnectionString, dialect,
                static e => e is SqliteException { SqliteExtendedErrorCode: 1555 or 2067 }),
            SqlDialect.SqlServer => new DbConnectionFactory(
                SqlClientFactory.Instance, options.ConnectionString, dialect,
                static e => e is SqlException { Number: 2601 or 2627 }),
            SqlDialect.PostgreSql => new DbConnectionFactory(
                NpgsqlFactory.Instance, options.ConnectionString, dialect,
                static e => e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }),
            _ => throw new InvalidOperationException($"Unsupported Database:Dialect '{dialect}'."),
        };
    }

    public static DbProviderFactory ProviderFactory(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite => SqliteFactory.Instance,
        SqlDialect.SqlServer => SqlClientFactory.Instance,
        SqlDialect.PostgreSql => NpgsqlFactory.Instance,
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect."),
    };

    public static WebApplication MapApiHealthChecks(this WebApplication app, string pattern)
    {
        app.MapHealthChecks(pattern, new HealthCheckOptions { ResponseWriter = WriteHealthResponseAsync })
            .AllowAnonymous();
        return app;
    }

    public static async Task PrepareDatabaseAsync(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        if (!options.MigrateAtStart)
        {
            return;
        }

        var runner = new SqlMigrationRunner(app.Services.GetRequiredService<IDbConnectionFactory>(), options.ParsedDialect);
        await runner.ApplyMigrationsAsync(Path.Combine(AppContext.BaseDirectory, "sql", "migrations"));
        if (options.SeedAtStart)
        {
            await runner.ApplySeedScriptsAsync(Path.Combine(AppContext.BaseDirectory, "sql", "seed"));
        }
    }

    private static Task WriteHealthResponseAsync(HttpContext context, HealthReport report)
    {
        if (report.Status == HealthStatus.Healthy)
        {
            return context.Response.WriteAsJsonAsync(s_healthyResponse, context.RequestAborted);
        }

        var problemDetails = context.RequestServices.GetRequiredService<IProblemDetailsService>();
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = "Service Unavailable",
            Detail = "The service is not ready.",
        };
        return ErrorHandling.WriteProblemAsync(context, problemDetails, problem, context.RequestAborted);
    }

    private sealed record HealthResponse(string Status);
}

/// <summary>Fails startup immediately when required Database settings are missing or invalid, naming where to set them.</summary>
internal sealed class DatabaseOptionsValidator(IHostEnvironment environment) : IValidateOptions<DatabaseOptions>
{
    private static readonly string s_allowedDialects = string.Join(", ", Enum.GetNames<SqlDialect>());

    public ValidateOptionsResult Validate(string? name, DatabaseOptions options)
    {
        var failures = new List<string>();
        var hasValidDialect = DatabaseSetup.TryParseDialect(options.Dialect, out var dialect);
        if (!hasValidDialect)
        {
            failures.Add(
                $"Database:Dialect '{options.Dialect}' is invalid. Allowed values: {s_allowedDialects}. " +
                "Set it in appsettings.json, user secrets (dotnet user-secrets set \"Database:Dialect\" \"<value>\" --project src/Tabularasa.Api), " +
                "or environment variable Database__Dialect.");
        }

        ValidateConnectionString(failures, options.ConnectionString, hasValidDialect, dialect);

        if (options.SeedAtStart && !environment.IsDevelopment())
        {
            failures.Add(
                $"Database:SeedAtStart must not be true in {environment.EnvironmentName}. " +
                $"Set Database:SeedAtStart to false in appsettings.{environment.EnvironmentName}.json or remove Database__SeedAtStart.");
        }

        if (options.SeedAtStart && !options.MigrateAtStart)
        {
            failures.Add(
                "Database:SeedAtStart requires Database:MigrateAtStart to be true " +
                "(set in appsettings.Development.json or user secrets).");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }

    private void ValidateConnectionString(
        List<string> failures, string connectionString, bool hasValidDialect, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            failures.Add(
                "Database:ConnectionString is missing. " +
                "In Development run: dotnet user-secrets set \"Database:ConnectionString\" \"<value>\" --project src/Tabularasa.Api. " +
                $"Outside Development set environment variable Database__ConnectionString or appsettings.{environment.EnvironmentName}.json outside Git.");
            return;
        }

        if (hasValidDialect && !IsValidConnectionString(dialect, connectionString))
        {
            failures.Add(
                $"Database:ConnectionString is not valid {dialect} syntax. " +
                $"Fix Database:ConnectionString in user secrets, environment variable Database__ConnectionString, or appsettings.{environment.EnvironmentName}.json.");
        }
    }

    private static bool IsValidConnectionString(SqlDialect dialect, string connectionString)
    {
        var builder = DatabaseSetup.ProviderFactory(dialect).CreateConnectionStringBuilder();
        if (builder is null)
        {
            return true;
        }

        try
        {
            builder.ConnectionString = connectionString;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>Verifies the database responds to a lightweight query without exposing internal error details.</summary>
internal sealed partial class DatabaseHealthCheck(
    IDbConnectionFactory connections,
    ILogger<DatabaseHealthCheck> logger) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await connections.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            command.CommandTimeout = 5;
            await command.ExecuteScalarAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception exception)
        {
            LogHealthCheckFailed(logger, exception);
            return HealthCheckResult.Unhealthy();
        }
    }

    [LoggerMessage(EventId = 2000, Level = LogLevel.Warning, Message = "Database health check failed.")]
    private static partial void LogHealthCheckFailed(ILogger logger, Exception exception);
}
