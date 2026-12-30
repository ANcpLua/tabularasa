using System.Data.Common;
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
/// inside <c>schema_migrations</c> so already-applied migrations are idempotent, concurrent starts
/// serialize cleanly, and tampered or out-of-order files fail loudly.
/// </summary>
public sealed class SqlMigrationRunner
{
    internal const string PostgresLockSql =
        "SELECT pg_advisory_lock(hashtextextended('tabularasa_schema_migrations:' || COALESCE(current_schema(), ''), 0))";

    internal const string PostgresUnlockSql =
        "SELECT pg_advisory_unlock(hashtextextended('tabularasa_schema_migrations:' || COALESCE(current_schema(), ''), 0))";

    internal const string SqlServerLockSql = """
        DECLARE @result INT;
        EXEC @result = sp_getapplock
            @Resource = N'tabularasa_schema_migrations',
            @LockMode = N'Exclusive',
            @LockOwner = N'Session',
            @LockTimeout = 30000;
        SELECT @result;
        """;

    internal const string SqlServerUnlockSql = """
        EXEC sp_releaseapplock
            @Resource = N'tabularasa_schema_migrations',
            @LockOwner = N'Session';
        """;

    private const string RecordMigrationSql = """
        INSERT INTO schema_migrations (name, sha256, applied_utc)
        VALUES (@Name, @Sha256, @AppliedUtc)
        """;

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

        var files = Directory.EnumerateFiles(migrationsDirectory, "*.sql")
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return _dialect switch
        {
            SqlDialect.Sqlite => await ApplyMigrationsSqliteAsync(connection, files, cancellationToken).ConfigureAwait(false),
            SqlDialect.PostgreSql or SqlDialect.SqlServer =>
                await ApplyMigrationsWithSessionLockAsync(connection, files, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unsupported SQL dialect: {_dialect}"),
        };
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
        return _dialect switch
        {
            SqlDialect.Sqlite => await ApplySeedScriptsSqliteAsync(connection, files, cancellationToken).ConfigureAwait(false),
            SqlDialect.PostgreSql or SqlDialect.SqlServer =>
                await ApplySeedScriptsWithSessionLockAsync(connection, files, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unsupported SQL dialect: {_dialect}"),
        };
    }

    private async Task<int> ApplySeedScriptsSqliteAsync(
        DbConnection connection,
        string[] files,
        CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(
            new CommandDefinition("PRAGMA busy_timeout = 30000;", cancellationToken: cancellationToken)).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition("BEGIN IMMEDIATE;", cancellationToken: cancellationToken)).ConfigureAwait(false);

        var active = true;
        try
        {
            foreach (var file in files)
            {
                var rawSql = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                var normalizedSql = NormalizeLineEndings(rawSql);
                await ExecuteBatchesAsync(connection, normalizedSql, transaction: null, cancellationToken).ConfigureAwait(false);
            }

            await connection.ExecuteAsync(
                new CommandDefinition("COMMIT;", cancellationToken: cancellationToken)).ConfigureAwait(false);
            active = false;
            return files.Length;
        }
        finally
        {
            if (active)
            {
                await CleanUpAsync(
                    static conn => conn.ExecuteAsync(new CommandDefinition("ROLLBACK;", cancellationToken: CancellationToken.None)),
                    connection).ConfigureAwait(false);
            }
        }
    }

    private async Task<int> ApplySeedScriptsWithSessionLockAsync(
        DbConnection connection,
        string[] files,
        CancellationToken cancellationToken)
    {
        await AcquireSessionLockAsync(connection, cancellationToken).ConfigureAwait(false);
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var file in files)
                {
                    var rawSql = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    var normalizedSql = NormalizeLineEndings(rawSql);
                    await ExecuteBatchesAsync(connection, normalizedSql, transaction, cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return files.Length;
            }
            catch
            {
                await CleanUpAsync(static tx => tx.RollbackAsync(CancellationToken.None), transaction).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            await CleanUpAsync(ReleaseSessionLockAsync, connection).ConfigureAwait(false);
        }
    }

    internal static string GetEnsureMigrationsTableSql(SqlDialect dialect) => dialect switch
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
        _ => throw new InvalidOperationException($"Unsupported SQL dialect: {dialect}"),
    };

    /// <summary>
    /// Splits a SQL Server script on standalone <c>GO</c> lines outside string literals,
    /// quoted/bracketed identifiers, and line or nested block comments.
    /// </summary>
    internal static IReadOnlyList<string> SplitSqlServerBatches(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var normalized = NormalizeLineEndings(sql);
        var batches = new List<string>();
        var current = new StringBuilder();
        var batchHasCode = false;

        var blockCommentDepth = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inBracket = false;

        var index = 0;
        while (index <= normalized.Length)
        {
            var lineEnd = normalized.IndexOf('\n', index);
            var isLastLine = lineEnd < 0;
            var line = isLastLine ? normalized[index..] : normalized[index..lineEnd];

            if (blockCommentDepth == 0 && !inSingleQuote && !inDoubleQuote && !inBracket && IsGoSeparatorLine(line))
            {
                FlushBatch(batches, current, batchHasCode);
                current.Clear();
                batchHasCode = false;
            }
            else
            {
                if (current.Length > 0)
                {
                    current.Append('\n');
                }

                current.Append(line);
                if (ScanLine(line, ref blockCommentDepth, ref inSingleQuote, ref inDoubleQuote, ref inBracket))
                {
                    batchHasCode = true;
                }
            }

            if (isLastLine)
            {
                break;
            }

            index = lineEnd + 1;
        }

        FlushBatch(batches, current, batchHasCode);
        return batches;
    }

    private async Task<IReadOnlyList<string>> ApplyMigrationsSqliteAsync(
        DbConnection connection,
        string[] files,
        CancellationToken cancellationToken)
    {
        // BEGIN IMMEDIATE acquires SQLite's write lock up front so a second startup waits up to busy_timeout
        // instead of racing on CREATE TABLE or hitting a DEFERRED-to-write SQLITE_BUSY deadlock.
        await connection.ExecuteAsync(
            new CommandDefinition("PRAGMA busy_timeout = 30000;", cancellationToken: cancellationToken)).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition("BEGIN IMMEDIATE;", cancellationToken: cancellationToken)).ConfigureAwait(false);

        var outerActive = true;
        try
        {
            await EnsureMigrationsTableAsync(connection, cancellationToken).ConfigureAwait(false);
            var pending = await PlanPendingMigrationsAsync(connection, files, cancellationToken).ConfigureAwait(false);
            var newlyApplied = new List<string>(pending.Count);

            foreach (var migration in pending)
            {
                await connection.ExecuteAsync(
                    new CommandDefinition("SAVEPOINT tabularasa_migration;", cancellationToken: cancellationToken))
                    .ConfigureAwait(false);
                try
                {
                    await ExecuteBatchesAsync(connection, migration.Sql, transaction: null, cancellationToken)
                        .ConfigureAwait(false);
                    await RecordMigrationAsync(connection, migration.Name, migration.Sha256, transaction: null, cancellationToken)
                        .ConfigureAwait(false);
                    await connection.ExecuteAsync(
                        new CommandDefinition("RELEASE SAVEPOINT tabularasa_migration;", cancellationToken: cancellationToken))
                        .ConfigureAwait(false);
                    newlyApplied.Add(migration.Name);
                }
                catch
                {
                    outerActive = false;
                    await CleanUpAsync(
                        static conn => conn.ExecuteAsync(new CommandDefinition(
                            "ROLLBACK TO SAVEPOINT tabularasa_migration; RELEASE SAVEPOINT tabularasa_migration; COMMIT;",
                            cancellationToken: CancellationToken.None)),
                        connection).ConfigureAwait(false);
                    throw;
                }
            }

            await connection.ExecuteAsync(
                new CommandDefinition("COMMIT;", cancellationToken: cancellationToken)).ConfigureAwait(false);
            outerActive = false;
            return newlyApplied;
        }
        finally
        {
            if (outerActive)
            {
                await CleanUpAsync(
                    static conn => conn.ExecuteAsync(new CommandDefinition("ROLLBACK;", cancellationToken: CancellationToken.None)),
                    connection).ConfigureAwait(false);
            }
        }
    }

    private async Task<IReadOnlyList<string>> ApplyMigrationsWithSessionLockAsync(
        DbConnection connection,
        string[] files,
        CancellationToken cancellationToken)
    {
        await AcquireSessionLockAsync(connection, cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureMigrationsTableAsync(connection, cancellationToken).ConfigureAwait(false);
            var pending = await PlanPendingMigrationsAsync(connection, files, cancellationToken).ConfigureAwait(false);
            var newlyApplied = new List<string>(pending.Count);

            foreach (var migration in pending)
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await ExecuteBatchesAsync(connection, migration.Sql, transaction, cancellationToken).ConfigureAwait(false);
                    await RecordMigrationAsync(connection, migration.Name, migration.Sha256, transaction, cancellationToken)
                        .ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    newlyApplied.Add(migration.Name);
                }
                catch
                {
                    await CleanUpAsync(static tx => tx.RollbackAsync(CancellationToken.None), transaction).ConfigureAwait(false);
                    throw;
                }
            }

            return newlyApplied;
        }
        finally
        {
            // Closing the connection gives the lock back as well.
            await CleanUpAsync(ReleaseSessionLockAsync, connection).ConfigureAwait(false);
        }
    }

    /// <summary>Tidies up after a failure. When that fails too, the first failure is the one worth reading.</summary>
    private static async Task CleanUpAsync<TState>(Func<TState, Task> cleanUp, TState state)
    {
        try
        {
            await cleanUp(state).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException)
        {
            // The caller is about to throw what went wrong first.
        }
    }

    private static async Task<List<PendingMigration>> PlanPendingMigrationsAsync(
        DbConnection connection,
        string[] files,
        CancellationToken cancellationToken)
    {
        const string selectSql = "SELECT name AS Name, sha256 AS Sha256 FROM schema_migrations";
        var existingRows = await connection.QueryAsync<AppliedRow>(
            new CommandDefinition(selectSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
        var applied = existingRows.ToDictionary(static r => r.Name, static r => r.Sha256, StringComparer.OrdinalIgnoreCase);
        var latestApplied = applied.Keys
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .LastOrDefault();

        var pending = new List<PendingMigration>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var rawSql = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            var normalizedSql = NormalizeLineEndings(rawSql);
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

            if (latestApplied is not null && StringComparer.OrdinalIgnoreCase.Compare(name, latestApplied) < 0)
            {
                throw new InvalidOperationException(
                    $"Migration '{name}' is out of order: '{latestApplied}' was already applied. Use a higher number.");
            }

            pending.Add(new PendingMigration(name, normalizedSql, sha256));
        }

        return pending;
    }

    private async Task ExecuteBatchesAsync(
        DbConnection connection,
        string normalizedSql,
        DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> batches = _dialect switch
        {
            SqlDialect.SqlServer => SplitSqlServerBatches(normalizedSql),
            SqlDialect.Sqlite or SqlDialect.PostgreSql => string.IsNullOrWhiteSpace(normalizedSql) ? [] : [normalizedSql],
            _ => throw new InvalidOperationException($"Unsupported SQL dialect: {_dialect}"),
        };

        foreach (var batch in batches)
        {
            await connection.ExecuteAsync(
                new CommandDefinition(batch, transaction: transaction, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
        }
    }

    private static Task<int> RecordMigrationAsync(
        DbConnection connection,
        string name,
        string sha256,
        DbTransaction? transaction,
        CancellationToken cancellationToken) =>
        connection.ExecuteAsync(
            new CommandDefinition(
                RecordMigrationSql,
                new
                {
                    Name = name,
                    Sha256 = sha256,
                    AppliedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                },
                transaction: transaction,
                cancellationToken: cancellationToken));

    private async Task AcquireSessionLockAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (_dialect == SqlDialect.PostgreSql)
        {
            await connection.ExecuteAsync(
                new CommandDefinition(PostgresLockSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
            return;
        }

        var result = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(SqlServerLockSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
        if (result < 0)
        {
            throw new InvalidOperationException(
                $"Could not acquire SQL Server migration lock (sp_getapplock returned {result}).");
        }
    }

    private Task<int> ReleaseSessionLockAsync(DbConnection connection)
    {
        var unlockSql = _dialect == SqlDialect.PostgreSql ? PostgresUnlockSql : SqlServerUnlockSql;
        return connection.ExecuteAsync(new CommandDefinition(unlockSql, cancellationToken: CancellationToken.None));
    }

    private Task<int> EnsureMigrationsTableAsync(DbConnection connection, CancellationToken cancellationToken) =>
        connection.ExecuteAsync(
            new CommandDefinition(GetEnsureMigrationsTableSql(_dialect), cancellationToken: cancellationToken));

    private static string NormalizeLineEndings(string sql) =>
        sql.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string ComputeSha256Hex(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexStringLower(hash);
    }

    private static void FlushBatch(List<string> batches, StringBuilder current, bool batchHasCode)
    {
        if (!batchHasCode)
        {
            return;
        }

        var text = current.ToString().Trim();
        if (text.Length > 0)
        {
            batches.Add(text);
        }
    }

    private static bool IsGoSeparatorLine(string line)
    {
        var i = 0;
        while (i < line.Length && char.IsWhiteSpace(line[i]))
        {
            i++;
        }

        if (i + 2 > line.Length
            || (line[i] != 'G' && line[i] != 'g')
            || (line[i + 1] != 'O' && line[i + 1] != 'o'))
        {
            return false;
        }

        i += 2;
        if (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_'))
        {
            return false;
        }

        // Only whitespace and comments may follow GO on the same line.
        while (i < line.Length)
        {
            if (char.IsWhiteSpace(line[i]))
            {
                i++;
                continue;
            }

            if (i + 1 < line.Length && line[i] == '-' && line[i + 1] == '-')
            {
                return true;
            }

            if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '*')
            {
                var depth = 1;
                i += 2;
                while (i < line.Length && depth > 0)
                {
                    if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                        continue;
                    }

                    if (i + 1 < line.Length && line[i] == '*' && line[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                        continue;
                    }

                    i++;
                }

                if (depth > 0)
                {
                    return false;
                }

                continue;
            }

            return false;
        }

        return true;
    }

    private static bool ScanLine(
        string line,
        ref int blockCommentDepth,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBracket)
    {
        var hasCode = false;
        var i = 0;
        while (i < line.Length)
        {
            if (blockCommentDepth > 0)
            {
                if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '*')
                {
                    blockCommentDepth++;
                    i += 2;
                    continue;
                }

                if (i + 1 < line.Length && line[i] == '*' && line[i + 1] == '/')
                {
                    blockCommentDepth--;
                    i += 2;
                    continue;
                }

                i++;
                continue;
            }

            if (inSingleQuote)
            {
                hasCode = true;
                if (line[i] == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }

                    inSingleQuote = false;
                }

                i++;
                continue;
            }

            if (inDoubleQuote)
            {
                hasCode = true;
                if (line[i] == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        i += 2;
                        continue;
                    }

                    inDoubleQuote = false;
                }

                i++;
                continue;
            }

            if (inBracket)
            {
                hasCode = true;
                if (line[i] == ']')
                {
                    if (i + 1 < line.Length && line[i + 1] == ']')
                    {
                        i += 2;
                        continue;
                    }

                    inBracket = false;
                }

                i++;
                continue;
            }

            if (i + 1 < line.Length && line[i] == '-' && line[i + 1] == '-')
            {
                break;
            }

            if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '*')
            {
                blockCommentDepth = 1;
                i += 2;
                continue;
            }

            if (line[i] == '\'')
            {
                inSingleQuote = true;
                hasCode = true;
                i++;
                continue;
            }

            if (line[i] == '"')
            {
                inDoubleQuote = true;
                hasCode = true;
                i++;
                continue;
            }

            if (line[i] == '[')
            {
                inBracket = true;
                hasCode = true;
                i++;
                continue;
            }

            if (!char.IsWhiteSpace(line[i]))
            {
                hasCode = true;
            }

            i++;
        }

        return hasCode;
    }

    private sealed record AppliedRow(string Name, string Sha256);

    private sealed record PendingMigration(string Name, string Sql, string Sha256);
}
