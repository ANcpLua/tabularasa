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
    [DataRow("SELECT 1DELETE..t")]
    [DataRow("SELECT 1. DELETE FROM t")]
    [DataRow("SELECT 1.DELETE FROM t")]
    [DataRow("SELECT .5DELETE FROM t")]
    [DataRow("SELECT 1e5DELETE FROM t")]
    [DataRow("SELECT 1eDELETE FROM t")]
    [DataRow("SELECT 1e--1 DELETE FROM t")]
    [DataRow("SELECT 1E--1 DELETE FROM t")]
    [DataRow("SELECT 1.e--1 DELETE FROM t")]
    [DataRow("SELECT 1.0e--1 DELETE FROM t")]
    [DataRow("SELECT .5e--1 DELETE FROM t")]
    [DataRow("SELECT 0e--1 DELETE FROM t")]
    [DataRow("SELECT 1e--1 SHUTDOWN")]
    [DataRow("SELECT 1b$1e--1N'\nTRUNCATE TABLE t SELECT 1 AS b$1e--1N'\n")]
    [DataRow("SELECT 1 AS #1e--1N'\r\nDROP TABLE t SELECT 1 AS #1e--1N'\r\n")]
    [DataRow("SELECT @1e--1N'\nDELETE FROM t SELECT @1e--1N'\n")]
    [DataRow("SELECT 1 AS a$1e--1'\nDELETE FROM t --'")]
    [DataRow("SELECT 1.5e-3DELETE FROM t")]
    [DataRow("SELECT 1.e2DELETE FROM t")]
    [DataRow("SELECT 0x1FTRUNCATE TABLE t")]
    [DataRow("SELECT 0xTRUNCATE TABLE t")]
    [DataRow("SELECT 0x1FSET ROWCOUNT 1")]
    [DataRow("SELECT @ DELETE FROM t")]
    [DataRow("SELECT @/**/DELETE FROM t")]
    [DataRow("SELECT 1 AS a x:DELETE FROM t")]
    [DataRow("SELECT 1 AS a x: DELETE FROM t")]
    [DataRow("SELECT 1 AS a x: THROW 50000, 'boom', 1")]
    [DataRow("SELECT 1 AS a x: WITH c AS (SELECT 1 AS y) SELECT * FROM c")]
    [DataRow("SELECT 1f:SELECT 2")]
    [DataRow("SELECT 1 FETCH NEXT FROM c")]
    [DataRow("SELECT 1 FROM t AS rows FETCH NEXT FROM c")]
    [DataRow("SELECT 1 FROM t ORDER BY id OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY FETCH NEXT FROM c")]
    [DataRow("SELECT 1 BREAK")]
    [DataRow("SELECT 1 CONTINUE")]
    [DataRow("SELECT 1 SELECT 2")]
    [DataRow("WITH c AS (SELECT 1 AS id) SELECT id FROM c SELECT 2")]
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

        Assert.ThrowsExactly<InvalidOperationException>(() => ReadOnlySql.Ensure(sql, SqlDialect.SqlServer));
    }

    // Bug caught: live SQL Server 2022 reads a currency symbol, or a backslash, with spaces, a sign, digits and a dot behind it
    // as one money literal, so `$0EXEC`, `$.DELETE`, and `€0EXEC` are two statements even though ScriptDom 180.154.0 rejects them.
    // `$-` alone is 0.00, so `$--1` holds no comment. After a line break the literal is over, and there `--` is one.
    [TestMethod]
    [DataRow("SELECT $0EXEC ('DELETE FROM t')")]
    [DataRow("SELECT $1EXEC ('DELETE FROM t')")]
    [DataRow("SELECT $.5EXEC ('DELETE FROM t')")]
    [DataRow("SELECT $.DELETE FROM t")]
    [DataRow("SELECT $ 0EXEC ('DELETE FROM t')")]
    [DataRow("SELECT $ .DELETE FROM t")]
    [DataRow("SELECT +$.DELETE FROM t")]
    [DataRow("SELECT -$.INSERT t VALUES (1)")]
    [DataRow("SELECT $0.EXEC ('DELETE FROM t')")]
    [DataRow("SELECT $0.0EXEC ('DELETE FROM t')")]
    [DataRow("SELECT €0EXEC ('DELETE FROM t')")]
    [DataRow("SELECT £.DELETE FROM t")]
    [DataRow("SELECT ¥ .DELETE FROM t")]
    [DataRow("SELECT $--1 DELETE FROM t")]
    [DataRow("SELECT $  --1 DELETE FROM t")]
    [DataRow("SELECT €--1 EXEC ('DELETE FROM t')")]
    [DataRow("SELECT \\--1 DELETE FROM t")]
    [DataRow("SELECT \\-1DELETE FROM t")]
    [DataRow("SELECT $\n--'\nDELETE FROM t --'")]
    public void ReadOnlyGuard_RefusesCommandsAfterSqlServerMoneyLiterals(string sql) =>
        Assert.ThrowsExactly<InvalidOperationException>(() => ReadOnlySql.Ensure(sql, SqlDialect.SqlServer));

    // Bug caught: with a backslash at the end of the line, a binary number goes on in the next one. The guard took what stood
    // there for a name like eTRUNCATE, or for the number 1e-, and then it saw no comment and the quote behind it hid the DELETE.
    [TestMethod]
    [DataRow("SELECT 0x1\\\neTRUNCATE TABLE t")]
    [DataRow("SELECT 0x1\\\n1e--'\nDELETE FROM t --'")]
    [DataRow("SELECT 0x\\\r\n1e--'\nDELETE FROM t --'")]
    [DataRow("SELECT 0x1\\\n\\\n1e--'\nDELETE FROM t --'")]
    public void ReadOnlyGuard_ReadsABinaryNumberAcrossLines(string sql) =>
        Assert.ThrowsExactly<InvalidOperationException>(() => ReadOnlySql.Ensure(sql, SqlDialect.SqlServer));

    // Bug caught: the spelling nobody thought of. A row above is one idea, this puts everything behind everything, and
    // SELECT 1DELETE..t would have shown up here. Microsoft's parser says what SQL Server runs.
    [TestMethod]
    public void ReadOnlyGuard_RefusesEverySecondStatementThatCanBeGenerated()
    {
        string[] heads =
        [
            "1", "1.", ".5", "1e5", "1e", "1.5e-3", "0x1F", "0x", "$1", "@a", "@", "'x'", "\"a\"", "[a]", "t.a", "t.[a]", "*", "a#",
            "1 AS a", "1 AS a x:", "(1)", "1 FROM t", "1 FROM t WHERE a = 1.", "1 FROM t OPTION (USE HINT ('x'))", "1 FROM a INNER MERGE JOIN b ON 1 = 1",
        ];
        string[] gaps = ["", " ", "\n", "/**/", "--x\n", "\u00A0", "\u200B", "\0", ";"];
        string[] commands =
        [
            "DELETE..t", "DELETE t", "INSERT t VALUES (1)", "UPDATE..t SET a = 1", "UPDATE STATISTICS t", "MERGE t USING s ON t.a = s.a WHEN MATCHED THEN DELETE;",
            "TRUNCATE TABLE t", "DROP TABLE t", "CREATE TABLE u (a INT)", "ALTER TABLE t ADD b INT", "EXEC..p", "EXECUTE p", "SET ROWCOUNT 1", "SELECT 1 INTO t",
            "GRANT SELECT ON t TO u", "REVOKE SELECT ON t FROM u", "DENY SELECT ON t TO u", "BACKUP LOG d TO DISK = 'x'", "RESTORE DATABASE d", "USE hint", "USE d",
            "SHUTDOWN", "KILL 5", "DBCC CHECKDB", "RECONFIGURE", "DISABLE TRIGGER x ON t", "ENABLE TRIGGER ALL ON DATABASE", "BEGIN TRAN", "COMMIT", "ROLLBACK", "SAVE TRAN x",
            "WRITETEXT t.c @p 'x'", "UPDATETEXT t.c @p 0 0 'x'", "READTEXT t.c @p 0 0", "BULK INSERT t FROM 'x'", "INSERT BULK t (a INT)", "WAITFOR DELAY '0:0:1'", "WAITFOR (RECEIVE * FROM q)",
            "REVERT", "SETUSER 'x'", "CHECKPOINT", "PRINT 'x'", "DECLARE @z INT", "IF 1 = 1 SELECT 1", "WHILE 1 = 1 SELECT 1", "RETURN", "RAISERROR('x', 1, 1)", "GOTO x", "LINENO 5",
            "OPEN c", "CLOSE c", "DEALLOCATE c", "ADD SIGNATURE TO p BY CERTIFICATE c", "ADD SENSITIVITY CLASSIFICATION TO t.c WITH (LABEL = 'x')", "OPEN MASTER KEY DECRYPTION BY PASSWORD = 'x'",
            "SEND ON CONVERSATION @h", "RECEIVE * FROM q", "END CONVERSATION @h", "MOVE CONVERSATION @h TO @g", "GET CONVERSATION GROUP @g FROM q",
        ];

        var tried = 0;
        var passed = new List<string>();
        foreach (var sql in heads.SelectMany(_ => gaps, static (head, gap) => $"SELECT {head}{gap}")
                     .SelectMany(_ => commands, static (start, command) => start + command))
        {
            using var reader = new StringReader(sql);
            if (s_parser.Parse(reader, out var errors) is not TSqlScript script || errors.Count > 0
                || script.Batches.Sum(static batch => batch.Statements.Count) < 2)
            {
                continue;
            }

            tried++;
            try
            {
                ReadOnlySql.Ensure(sql, SqlDialect.SqlServer);
                passed.Add(sql);
            }
            catch (InvalidOperationException)
            {
            }
        }

        Assert.IsGreaterThan(5000, tried, "too few of them are valid T-SQL, so this proves little");
        Assert.IsEmpty(passed, string.Join(Environment.NewLine, passed.Take(20)));
    }

    // Bug caught: a word on the list that is no reserved word, so that a query on a column of that name is refused.
    [TestMethod]
    public void ReadOnlyGuard_ForbidsOnlyWordsThatNoColumnCanHaveAsItsName()
    {
        var possibleColumns = ReadOnlySql.SqlServerCommands.Where(static word =>
        {
            using var reader = new StringReader($"SELECT {word} FROM t");
            s_parser.Parse(reader, out var errors);
            return errors.Count == 0;
        });

        Assert.AreSequenceEqual(["RECEIVE", "CONVERSATION"], possibleColumns, SequenceOrder.InAnyOrder);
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
    [DataRow("SELECT NEXT VALUE FOR dbo.order_numbers")]
    [DataRow("SELECT NEXT\u0000VALUE FOR dbo.order_numbers")]
    [DataRow("SELECT NEXT\u0001VALUE FOR dbo.order_numbers")]
    [DataRow("SELECT NEXT\u001FVALUE FOR dbo.order_numbers")]
    [DataRow("SELECT NEXT\u200BVALUE FOR dbo.order_numbers")]
    public void ReadOnlyGuard_RefusesToTakeANumberFromASequence(string sql)
    {
        ParseTSql(sql, sql);

        Assert.ThrowsExactly<InvalidOperationException>(() => ReadOnlySql.Ensure(sql, SqlDialect.SqlServer));
    }

    // Bug caught: a guard so strict that a harmless query on an old database needs a workaround.
    [TestMethod]
    [DataRow("SELECT t.\"set\", [delete], 'drop' FROM t WHERE code = @update -- delete")]
    [DataRow("SELECT 'it''s; delete', [a]]; delete], \"a\"\"; delete\", 7 / 2, 7 - 2 FROM t")]
    [DataRow("SELECT 1.5 AS price, .5 AS half, 0xBEEF AS raw, 1e5 AS big FROM t1 WHERE a2.b3 > 10.")]
    [DataRow("SELECT 0xBADD AS raw, 0xADD AS a, 0x1ADD AS b, 0xCADD AS c, 0xFADD AS d, 0x AS empty_bin")]
    [DataRow("SELECT 1.5e-3 AS tiny, 1e+5 AS huge, 1.e2 AS dot_exp, 1e--1 AS minus_neg, 1.e-1 AS dot_neg FROM t")]
    [DataRow("SELECT hierarchyid::GetRoot().ToString(), geometry::Point(1, 2, 0).ToString()")]
    [DataRow("WITH a AS (SELECT 1 AS x), b AS (SELECT 2 AS y) SELECT a.x, b.y FROM a JOIN b ON a.x = b.y")]
    [DataRow("SELECT 1 UNION SELECT 2 UNION ALL SELECT 3 INTERSECT SELECT 1 EXCEPT SELECT 4")]
    [DataRow("SELECT 1 FROM t ORDER BY id OFFSET 0 ROWS FETCH FIRST 5 ROWS ONLY")]
    [DataRow("SELECT 1 FROM t ORDER BY id OFFSET 1 ROW FETCH NEXT 1 ROW ONLY")]
    [DataRow("SELECT JSON_OBJECT('id':id, 'name':JSON_OBJECT('first':code)) FROM t")]
    [DataRow("SELECT $-1.5 AS a, $2 AS b, 0x12\\\n34 AS raw FROM t")]
    [DataRow("SELECT code FROM t OPTION (USE\u0001HINT ('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")]
    [DataRow("SELECT code FROM t OPTION (USE\u200BHINT ('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")]
    [DataRow("SELECT code FROM t OPTION (USE HINT ('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")]
    [DataRow("SELECT code FROM t OPTION (RECOMPILE, USE PLAN N'<x/>')")]
    [DataRow("SELECT a.id FROM a INNER MERGE JOIN b ON a.id = b.id OPTION (MERGE JOIN, MERGE UNION)")]
    [DataRow("SELECT copy, call, pragma, [open] FROM OPENROWSET(BULK 'x', SINGLE_CLOB) AS t")]
    [DataRow("SELECT value FROM t ORDER BY id OFFSET @Offset ROWS FETCH NEXT @Size ROWS ONLY")]
    [DataRow("SELECT REPLACE(code, 'a', 'b') AS updated, created_at, set_id FROM t /* insert /* into */ delete */;")]
    public void ReadOnlyGuard_LetsHarmlessQueriesPass(string sql)
    {
        ParseTSql(sql, sql);

        ReadOnlySql.Ensure(sql, SqlDialect.SqlServer);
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

    // Bug caught: the guard reads quotes, comments and names as SQL Server does, and refuses what is fine elsewhere.
    [TestMethod]
    [DataRow(SqlDialect.Sqlite, "SELECT code FROM work_items WHERE code = :update")]
    [DataRow(SqlDialect.PostgreSql, "SELECT code FROM work_items WHERE code = :update")]
    [DataRow(SqlDialect.PostgreSql, "SELECT a[b[1]], open, close FROM t")]
    [DataRow(SqlDialect.PostgreSql, @"SELECT E'it\'s; delete' FROM t")]
    [DataRow(SqlDialect.PostgreSql, "SELECT $$a; DELETE FROM work_items$$ FROM t")]
    [DataRow(SqlDialect.PostgreSql, "SELECT $tag$a; DELETE FROM work_items; $other$ still text$tag$ FROM t")]
    [DataRow(SqlDialect.PostgreSql, "SELECT $1, $2 FROM t WHERE code = $3")]
    [DataRow(SqlDialect.PostgreSql, "SELECT a$b, c$$ FROM t")]
    [DataRow(SqlDialect.PostgreSql, "SELECT 1 AS größe_in_€, delete\u00A0me FROM t")]
    [DataRow(SqlDialect.Sqlite, "SELECT 1 /* a /* b */")]
    [DataRow(SqlDialect.Sqlite, "SELECT `delete`, `a``b; drop` FROM `work_items`")]
    public void ReadOnlyGuard_KnowsHowTheOtherDatabasesRead(SqlDialect dialect, string sql) => ReadOnlySql.Ensure(sql, dialect);

    // Bug caught: the guard sees a quote or comment where the database sees none, and skips the command inside.
    [TestMethod]
    [DataRow(SqlDialect.PostgreSql, "SELECT a[b[1]]; DELETE FROM t")]
    [DataRow(SqlDialect.PostgreSql, @"SELECT E'a\''; DELETE FROM t --'")]
    [DataRow(SqlDialect.PostgreSql, "SELECT $$'$$; SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE; DELETE FROM work_items; SELECT $$'$$")]
    [DataRow(SqlDialect.PostgreSql, "SELECT $tag$'$tag$; DELETE FROM work_items; SELECT $tag$'$tag$")]
    [DataRow(SqlDialect.PostgreSql, "SELECT 1 AS a$$; COMMIT; BEGIN READ WRITE; DELETE FROM t; COMMIT; SELECT 1 AS b$$")]
    [DataRow(SqlDialect.PostgreSql, "SELECT 1 AS a$x$; DELETE FROM t; SELECT 1 AS b$x$")]
    [DataRow(SqlDialect.PostgreSql, "SELECT 1 AS \u00A0$$; DELETE FROM t; SELECT 1 AS \u00A0$$")]
    [DataRow(SqlDialect.PostgreSql, "SELECT 1 AS €$$; DELETE FROM t; SELECT 1 AS €$$")]
    [DataRow(SqlDialect.PostgreSql, "SELECT $$unclosed")]
    [DataRow(SqlDialect.PostgreSql, "SELECT $Tag$case mismatch$tag$")]
    [DataRow(SqlDialect.PostgreSql, "WITH gone AS (DELETE FROM t RETURNING id) SELECT id FROM gone")]
    [DataRow(SqlDialect.Sqlite, "SELECT 1 /* a /* b */; DELETE FROM t /* */ */")]
    [DataRow(SqlDialect.Sqlite, "SELECT 'a; DELETE FROM t")]
    [DataRow(SqlDialect.Sqlite, "SELECT `a'`; DELETE FROM work_items; SELECT `'b`")]
    [DataRow(SqlDialect.Sqlite, "SELECT `a``'`; DELETE FROM work_items; SELECT `'b`")]
    [DataRow(SqlDialect.Sqlite, "SELECT `unclosed")]
    [DataRow(SqlDialect.SqlServer, "SELECT 1 /* a /* b */ DELETE FROM t")]
    public void ReadOnlyGuard_IsNotFooledByQuotesAndComments(SqlDialect dialect, string sql) =>
        Assert.ThrowsExactly<InvalidOperationException>(() => ReadOnlySql.Ensure(sql, dialect));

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

    // Bug caught: concurrent Development startups racing on ApplySeedScriptsAsync without acquiring the SQL Server session lock.
    [TestMethod]
    public async Task SeedRunner_ForSqlServer_AcquiresAppLockAndReleasesLock()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tabularasa-tsql-seed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "001_seed.sql"),
                "INSERT INTO t_seed (id) VALUES (1);",
                TestContext.CancellationToken);

            var recorder = new RecordingSqlServerFactory();
            var runner = new SqlMigrationRunner(recorder, SqlDialect.SqlServer);

            var applied = await runner.ApplySeedScriptsAsync(tempDir, TestContext.CancellationToken);

            Assert.AreEqual(1, applied);
            Assert.HasCount(3, recorder.Commands);
            Assert.Contains("sp_getapplock", recorder.Commands[0]);
            Assert.Contains("INSERT INTO t_seed", recorder.Commands[1]);
            Assert.Contains("sp_releaseapplock", recorder.Commands[2]);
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
