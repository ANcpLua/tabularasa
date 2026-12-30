using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Npgsql;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Data.Tests;

/// <summary>
/// Parses every SQL Server query, migration, seed script, and GO batch with Microsoft's official T-SQL parser
/// (SQL Server 2022 grammar) so T-SQL syntax is checked even where no arm64 SQL Server container runs.
/// </summary>
[TestClass]
public sealed class SqlServerSqlTests
{
    private static readonly TSql160Parser s_parser = new(initialQuotedIdentifiers: true);

    public TestContext TestContext { get; set; } = null!;

    // Bug caught: SQLite/PostgreSQL-only syntax entering sql/migrations or sql/seed that SQL Server would reject.
    [TestMethod]
    public void AllMigrationAndSeedScripts_ParseAsValidTSql()
    {
        var files = Directory.EnumerateFiles(DatabaseTestBase.FindRepoPath("sql", "migrations"), "*.sql")
            .Concat(Directory.EnumerateFiles(DatabaseTestBase.FindRepoPath("sql", "seed"), "*.sql"))
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.IsNotEmpty(files);
        foreach (var file in files)
        {
            var sql = File.ReadAllText(file);
            var script = ParseTSql(sql, Path.GetFileName(file));
            Assert.IsNotEmpty(script.Batches, $"{Path.GetFileName(file)} produced no T-SQL batches.");
        }
    }

    // Bug caught: T-SQL syntax error in SqlMigrationRunner's SQL Server DDL/applock or WorkItemRepository's SQL Server queries.
    [TestMethod]
    public void GeneratedSqlServerStatements_ParseAsValidTSql()
    {
        ParseTSql(SqlMigrationRunner.GetEnsureMigrationsTableSql(SqlDialect.SqlServer), "EnsureMigrationsTable");
        ParseTSql(SqlMigrationRunner.SqlServerLockSql, "SqlServerLockSql");
        ParseTSql(SqlMigrationRunner.SqlServerUnlockSql, "SqlServerUnlockSql");

        WorkItemFilter[] filters =
        [
            new(),
            new(WorkItemStatus.Open),
            new(Text: "100%"),
            new(WorkItemStatus.InProgress, "order_1"),
        ];

        var page = new PageRequest(2, 25);
        foreach (var filter in filters)
        {
            var (whereClause, _) = WorkItemRepository.BuildSearchQuery(filter, page, SqlDialect.SqlServer);
            ParseTSql(WorkItemRepository.BuildCountSql(whereClause), $"Count({whereClause})");
            ParseTSql(WorkItemRepository.BuildPageSql(whereClause, SqlDialect.SqlServer), $"Page({whereClause})");
        }
    }

    // Bug caught: a command that SQL Server runs and ReadOnlyDatabase takes for a name. T-SQL needs no semicolon between
    // two statements and no space behind a number, and SQL Server knows no read-only connection that would stop it.
    [TestMethod]
    [DataRow("SELECT 1 DELETE FROM t")]
    [DataRow("SELECT 1; SELECT 2")]
    [DataRow("SELECT 'it''s' DELETE FROM t")]
    [DataRow("SELECT 'x'DELETE FROM t")]
    [DataRow("SELECT \"a\"\"b\" DELETE FROM t")]
    [DataRow("SELECT [a]]b] DELETE FROM t")]
    [DataRow("SELECT 1 /* /* note */ */ DELETE FROM t")]
    [DataRow("SELECT 1 -- note\nDELETE FROM t")]
    [DataRow("SELECT 1 AS a INSERT t VALUES (1)")]
    [DataRow("SELECT 1 AS a UPDATE STATISTICS t")]
    [DataRow("SELECT 1 AS a MERGE t USING s ON t.id = s.id WHEN MATCHED THEN DELETE;")]
    [DataRow("SELECT 1 AS a CREATE TABLE u (id INT)")]
    [DataRow("SELECT 1 AS a ALTER TABLE t ADD c INT")]
    [DataRow("SELECT 1 AS a DROP TABLE t")]
    [DataRow("SELECT 1 AS a TRUNCATE TABLE t")]
    [DataRow("SELECT 1 AS a GRANT SELECT ON t TO u")]
    [DataRow("SELECT 1 AS a REVOKE SELECT ON t FROM u")]
    [DataRow("SELECT 1 AS a DENY SELECT ON t TO u")]
    [DataRow("SELECT 1 AS a EXEC p")]
    [DataRow("SELECT 1 AS a EXECUTE p")]
    [DataRow("SELECT 1 AS a SET ROWCOUNT 1")]
    [DataRow("SELECT 1. DELETE FROM t")]
    [DataRow("SELECT 1.DELETE FROM t")]
    [DataRow("SELECT .5DELETE FROM t")]
    [DataRow("SELECT 1e5DELETE FROM t")]
    [DataRow("SELECT 0x1FTRUNCATE TABLE t")]
    [DataRow("SELECT @ DELETE FROM t")]
    [DataRow("SELECT @/**/DELETE FROM t")]
    [DataRow("SELECT 1 AS a x:DELETE FROM t")]
    [DataRow("SELECT 1 AS a x: DELETE FROM t")]
    [DataRow("SELECT 1 AS a DISABLE TRIGGER x ON t")]
    [DataRow("SELECT 1 AS a BACKUP DATABASE d TO DISK = 'x'")]
    [DataRow("SELECT 1 AS a RESTORE DATABASE d FROM DISK = 'x'")]
    [DataRow("SELECT 1 AS a SHUTDOWN")]
    [DataRow("SELECT 1.SHUTDOWN")]
    [DataRow("SELECT 1 AS a KILL 53")]
    [DataRow("SELECT 1 AS a DBCC FREEPROCCACHE")]
    [DataRow("SELECT 1 AS a RECONFIGURE")]
    [DataRow("SELECT 1 AS a USE other")]
    [DataRow("SELECT 1 AS a BEGIN TRANSACTION")]
    [DataRow("SELECT 1 AS a COMMIT")]
    [DataRow("SELECT 1 AS a ROLLBACK")]
    [DataRow("SELECT 1 AS a WRITETEXT t.c @p 'x'")]
    [DataRow("SELECT 1 AS a UPDATETEXT t.c @p 0 0 'x'")]
    public void ReadOnlyGuard_RefusesASecondStatementThatSqlServerWouldRun(string sql)
    {
        var statements = ParseTSql(sql, sql).Batches.SelectMany(static batch => batch.Statements);
        Assert.IsGreaterThan(1, statements.Count(), "SQL Server reads one statement here, so this row proves nothing");

        Assert.ThrowsExactly<InvalidOperationException>(() => ReadOnlyDatabase.EnsureReadOnlySql(sql, SqlDialect.SqlServer));
    }

    // Bug caught: one of the three ways to read that sends its SQL without asking the guard.
    [TestMethod]
    public async Task ReadOnlyDatabase_AsksTheGuardInEveryMethod()
    {
        const string sql = "DELETE FROM t";
        var readOnly = new ReadOnlyDatabase(SqliteFactory.Instance, "Data Source=not-there.db", SqlDialect.Sqlite);
        var ct = TestContext.CancellationToken;

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => readOnly.QueryAsync<int>(sql, cancellationToken: ct));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => readOnly.QuerySingleOrDefaultAsync<int>(sql, cancellationToken: ct));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => readOnly.ExecuteScalarAsync<int>(sql, cancellationToken: ct));
    }

    // Bug caught: a legacy query that takes the next number from a sequence and so uses it up.
    [TestMethod]
    public void ReadOnlyGuard_RefusesToTakeANumberFromASequence()
    {
        const string sql = "SELECT NEXT VALUE FOR dbo.order_numbers";
        ParseTSql(sql, sql);

        Assert.ThrowsExactly<InvalidOperationException>(() => ReadOnlyDatabase.EnsureReadOnlySql(sql, SqlDialect.SqlServer));
    }

    // Bug caught: a guard so strict that a harmless query on an old database needs a workaround.
    [TestMethod]
    [DataRow("SELECT t.\"set\", [delete], 'drop' FROM t WHERE code = @update -- delete")]
    [DataRow("SELECT 'it''s; delete', [a]]; delete], \"a\"\"; delete\", 7 / 2, 7 - 2 FROM t")]
    [DataRow("SELECT 1.5 AS price, .5 AS half, 0xBEEF AS raw, 1e5 AS big FROM t1 WHERE a2.b3 > 10.")]
    [DataRow("SELECT value FROM t ORDER BY id OFFSET @Offset ROWS FETCH NEXT @Size ROWS ONLY")]
    [DataRow("SELECT REPLACE(code, 'a', 'b') AS updated, created_at, set_id FROM t /* insert /* into */ delete */;")]
    public void ReadOnlyGuard_LetsHarmlessQueriesPass(string sql)
    {
        ParseTSql(sql, sql);

        ReadOnlyDatabase.EnsureReadOnlySql(sql, SqlDialect.SqlServer);
    }

    // Bug caught: the search_path of the old database is lost, and the query reads other tables or none.
    [TestMethod]
    public void ReadOnlyConnection_KeepsTheOptionsItWasGiven()
    {
        var connectionString = ReadOnlyDatabase.ReadOnly(
            NpgsqlFactory.Instance, "Host=db;Options=-c search_path=alt", SqlDialect.PostgreSql);

        Assert.AreEqual(
            "-c search_path=alt -c default_transaction_read_only=on",
            new NpgsqlConnectionStringBuilder(connectionString).Options);
    }

    // Bug caught: :update refused as a command where it is the name of a parameter.
    [TestMethod]
    [DataRow(SqlDialect.Sqlite)]
    [DataRow(SqlDialect.PostgreSql)]
    public void ReadOnlyGuard_KnowsParametersWithAColon(SqlDialect dialect) =>
        ReadOnlyDatabase.EnsureReadOnlySql("SELECT code FROM work_items WHERE code = :update", dialect);

    // Bug caught: splitting on GO inside strings, line comments, nested block comments, identifiers, or words like GOTO.
    [TestMethod]
    public void SplitSqlServerBatches_IgnoresGoInCommentsStringsAndIdentifiers_AndMatchesScriptDom()
    {
        const string scriptText = """
            -- GO in a single-line comment must not split
            /*
            GO
            /* nested block comment */
            GO
            */
            CREATE TABLE sample_go (
                [GO] VARCHAR(50) NOT NULL,
                "GO" VARCHAR(50) NOT NULL
            );
            GO -- lowercase/uppercase with trailing comment
            INSERT INTO sample_go ([GO], "GO") VALUES ('line1
            GO
            it''s
            GO
            line2', 'GOOD');
            go /* inline comment */
            GOTO done;
            done:
            SELECT [GO] FROM sample_go;
            GO
            -- trailing comment only, must not create an empty batch
            """;

        var fullParsed = ParseTSql(scriptText, "FullGoScript");
        var batches = SqlMigrationRunner.SplitSqlServerBatches(scriptText);

        Assert.HasCount(fullParsed.Batches.Count, batches);
        Assert.HasCount(3, batches);
        Assert.Contains("CREATE TABLE sample_go", batches[0]);
        Assert.Contains("'line1\nGO\nit''s\nGO\nline2'", batches[1]);
        Assert.Contains("GOTO done;", batches[2]);

        foreach (var batch in batches)
        {
            var parsedBatch = ParseTSql(batch, "SplitBatch");
            Assert.HasCount(1, parsedBatch.Batches, $"Each split batch must be a single T-SQL batch:\n{batch}");
        }
    }

    // Bug caught: SqlMigrationRunner forgetting to split GO batches or acquire/release sp_getapplock for SqlDialect.SqlServer.
    [TestMethod]
    public async Task MigrationRunner_ForSqlServer_AcquiresAppLockSplitsGoBatchesAndReleasesLock()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tabularasa-tsql-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "001_two_batches.sql"),
                """
                CREATE TABLE t_batch (id INT NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL);
                GO
                INSERT INTO t_batch (id, label) VALUES (1, 'keep
                GO
                together');
                GO
                """,
                TestContext.CancellationToken);

            var recorder = new RecordingSqlServerFactory();
            var runner = new SqlMigrationRunner(recorder, SqlDialect.SqlServer);

            var applied = await runner.ApplyMigrationsAsync(tempDir, TestContext.CancellationToken);

            Assert.AreSequenceEqual(["001_two_batches.sql"], applied);
            Assert.HasCount(7, recorder.Commands);
            Assert.Contains("sp_getapplock", recorder.Commands[0]);
            Assert.Contains("OBJECT_ID(N'schema_migrations'", recorder.Commands[1]);
            Assert.Contains("FROM schema_migrations", recorder.Commands[2]);
            Assert.Contains("CREATE TABLE t_batch", recorder.Commands[3]);
            Assert.DoesNotContain("\nGO", recorder.Commands[3]);
            Assert.Contains("'keep\nGO\ntogether'", recorder.Commands[4]);
            Assert.Contains("INSERT INTO schema_migrations", recorder.Commands[5]);
            Assert.Contains("sp_releaseapplock", recorder.Commands[6]);

            foreach (var sql in recorder.Commands)
            {
                ParseTSql(sql, "RecordedCommand");
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static TSqlScript ParseTSql(string sql, string label)
    {
        using var reader = new StringReader(sql);
        var fragment = s_parser.Parse(reader, out var errors);
        Assert.IsEmpty(
            errors,
            $"T-SQL parse errors in {label}: {string.Join("; ", errors.Select(static e => $"L{e.Line}:C{e.Column} {e.Message}"))}");
        return Assert.IsInstanceOfType<TSqlScript>(fragment);
    }

    /// <summary>Records SQL sent by SqlMigrationRunner in SqlServer mode without needing a live SQL Server instance.</summary>
    private sealed class RecordingSqlServerFactory : IDbConnectionFactory
    {
        public List<string> Commands { get; } = [];

        public SqlDialect Dialect => SqlDialect.SqlServer;

        public bool IsUniqueViolation(DbException exception) => false;

        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DbConnection>(new RecordingConnection(Commands));
    }

    private sealed class RecordingConnection(List<string> commands) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Open;

        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "fake";

        public override string DataSource => "fake";

        public override string ServerVersion => "16.0";

        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName)
        {
        }

        public override void Close() => _state = ConnectionState.Closed;

        public override void Open() => _state = ConnectionState.Open;

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new RecordingTransaction(this);

        protected override DbCommand CreateDbCommand() => new RecordingCommand(this, commands);
    }

    private sealed class RecordingTransaction(DbConnection connection) : DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
        }
    }

    private sealed class RecordingCommand(DbConnection connection, List<string> commands) : DbCommand
    {
        private readonly RecordingParameterCollection _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = "";

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; } = CommandType.Text;

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; } = connection;

        protected override DbParameterCollection DbParameterCollection => _parameters;

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override int ExecuteNonQuery()
        {
            commands.Add(CommandText);
            return 1;
        }

        public override object ExecuteScalar()
        {
            commands.Add(CommandText);
            return 0;
        }

        public override void Prepare()
        {
        }

        protected override DbParameter CreateDbParameter() => new RecordingParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            commands.Add(CommandText);
            return new EmptyReader();
        }
    }

    private sealed class RecordingParameter : DbParameter
    {
        public override DbType DbType { get; set; }

        public override ParameterDirection Direction { get; set; }

        public override bool IsNullable { get; set; }

        [AllowNull]
        public override string ParameterName { get; set; } = "";

        public override int Size { get; set; }

        [AllowNull]
        public override string SourceColumn { get; set; } = "";

        public override bool SourceColumnNullMapping { get; set; }

        public override object? Value { get; set; }

        public override void ResetDbType()
        {
        }
    }

    private sealed class RecordingParameterCollection : DbParameterCollection
    {
        private readonly List<object> _items = [];

        public override int Count => _items.Count;

        public override object SyncRoot => _items;

        public override int Add(object value)
        {
            _items.Add(value);
            return _items.Count - 1;
        }

        public override void AddRange(Array values)
        {
            foreach (var v in values)
            {
                _items.Add(v!);
            }
        }

        public override void Clear() => _items.Clear();

        public override bool Contains(object value) => _items.Contains(value);

        public override bool Contains(string value) => false;

        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);

        public override IEnumerator GetEnumerator() => _items.GetEnumerator();

        public override int IndexOf(object value) => _items.IndexOf(value);

        public override int IndexOf(string parameterName) => -1;

        public override void Insert(int index, object value) => _items.Insert(index, value);

        public override void Remove(object value) => _items.Remove(value);

        public override void RemoveAt(int index) => _items.RemoveAt(index);

        public override void RemoveAt(string parameterName)
        {
        }

        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];

        protected override DbParameter GetParameter(string parameterName) => throw new KeyNotFoundException(parameterName);

        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value)
        {
        }
    }

    private sealed class EmptyReader : DbDataReader
    {
        public override int FieldCount => 0;

        public override bool HasRows => false;

        public override bool IsClosed => false;

        public override int RecordsAffected => 0;

        public override int Depth => 0;

        public override object this[int ordinal] => throw new NotSupportedException();

        public override object this[string name] => throw new NotSupportedException();

        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();

        public override byte GetByte(int ordinal) => throw new NotSupportedException();

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;

        public override char GetChar(int ordinal) => throw new NotSupportedException();

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;

        public override string GetDataTypeName(int ordinal) => "";

        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();

        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();

        public override double GetDouble(int ordinal) => throw new NotSupportedException();

        public override IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();

        public override Type GetFieldType(int ordinal) => typeof(object);

        public override float GetFloat(int ordinal) => throw new NotSupportedException();

        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

        public override short GetInt16(int ordinal) => throw new NotSupportedException();

        public override int GetInt32(int ordinal) => throw new NotSupportedException();

        public override long GetInt64(int ordinal) => throw new NotSupportedException();

        public override string GetName(int ordinal) => "";

        public override int GetOrdinal(string name) => -1;

        public override string GetString(int ordinal) => throw new NotSupportedException();

        public override object GetValue(int ordinal) => throw new NotSupportedException();

        public override int GetValues(object[] values) => 0;

        public override bool IsDBNull(int ordinal) => true;

        public override bool NextResult() => false;

        public override bool Read() => false;
    }
}
