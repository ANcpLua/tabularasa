using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;

namespace Tabularasa.Data;

public enum SqlDialect
{
    Sqlite = 0,
    PostgreSql = 1,
    SqlServer = 2,
}

/// <summary>
/// Applies numbered <c>*.sql</c> files in ordinal order, recording each file's normalized SHA-256
/// inside <c>schema_migrations</c> so already-applied migrations are idempotent and tampering fails loudly.
/// </summary>
public sealed class SqlMigrationRunner
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly SqlDialect _dialect;

    public SqlMigrationRunner(IDbConnectionFactory connectionFactory, SqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        if (!Enum.IsDefined(dialect))
        {
            throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect.");
        }

        _connectionFactory = connectionFactory;
        _dialect = dialect;
    }

    public async Task<IReadOnlyList<string>> ApplyMigrationsAsync(
        string migrationsDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(migrationsDirectory);
        if (!Directory.Exists(migrationsDirectory))
        {
            throw new DirectoryNotFoundException($"Migrations directory not found: {migrationsDirectory}");
        }

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await EnsureMigrationsTableAsync(connection, cancellationToken).ConfigureAwait(false);

        const string selectSql = "SELECT name AS Name, sha256 AS Sha256 FROM schema_migrations";
        var existingRows = await connection.QueryAsync<AppliedRow>(
            new CommandDefinition(selectSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
        var applied = existingRows.ToDictionary(r => r.Name, r => r.Sha256, StringComparer.OrdinalIgnoreCase);

        var files = Directory.EnumerateFiles(migrationsDirectory, "*.sql")
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var newlyApplied = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var rawSql = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            var normalizedSql = rawSql.Replace("\r\n", "\n", StringComparison.Ordinal);
            var sha256 = ComputeSha256Hex(normalizedSql);

            if (applied.TryGetValue(name, out var recordedHash))
            {
                if (!string.Equals(recordedHash, sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Migration '{name}' was modified after being applied (recorded {recordedHash}, current {sha256}).");
                }

                continue;
            }

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(normalizedSql, transaction: transaction, cancellationToken: cancellationToken))
                    .ConfigureAwait(false);

                const string recordSql = """
                    INSERT INTO schema_migrations (name, sha256, applied_utc)
                    VALUES (@Name, @Sha256, @AppliedUtc)
                    """;

                await connection.ExecuteAsync(
                    new CommandDefinition(
                        recordSql,
                        new
                        {
                            Name = name,
                            Sha256 = sha256,
                            AppliedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        },
                        transaction: transaction,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                newlyApplied.Add(name);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }

        return newlyApplied;
    }

    public async Task<int> ApplySeedScriptsAsync(
        string seedDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(seedDirectory);
        if (!Directory.Exists(seedDirectory))
        {
            throw new DirectoryNotFoundException($"Seed directory not found: {seedDirectory}");
        }

        var files = Directory.EnumerateFiles(seedDirectory, "*.sql")
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var file in files)
            {
                var sql = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                await connection.ExecuteAsync(
                    new CommandDefinition(sql, transaction: transaction, cancellationToken: cancellationToken))
                    .ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return files.Length;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private Task<int> EnsureMigrationsTableAsync(System.Data.Common.DbConnection connection, CancellationToken cancellationToken)
    {
        var ddl = _dialect switch
        {
            SqlDialect.SqlServer => """
                IF OBJECT_ID(N'schema_migrations', N'U') IS NULL
                BEGIN
                    CREATE TABLE schema_migrations (
                        name        VARCHAR(255) NOT NULL PRIMARY KEY,
                        sha256      VARCHAR(64)  NOT NULL,
                        applied_utc VARCHAR(40)  NOT NULL
                    );
                END
                """,
            SqlDialect.Sqlite or SqlDialect.PostgreSql => """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    name        VARCHAR(255) NOT NULL PRIMARY KEY,
                    sha256      VARCHAR(64)  NOT NULL,
                    applied_utc VARCHAR(40)  NOT NULL
                )
                """,
            _ => throw new InvalidOperationException($"Unsupported SQL dialect: {_dialect}"),
        };

        return connection.ExecuteAsync(new CommandDefinition(ddl, cancellationToken: cancellationToken));
    }

    private static string ComputeSha256Hex(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexStringLower(hash);
    }

    private sealed record AppliedRow(string Name, string Sha256);
}
