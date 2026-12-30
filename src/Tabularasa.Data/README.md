# Tabularasa.Data — Datenzugriff ohne Entity Framework

Dieses Projekt kapselt sämtliches SQL hinter `IDbConnectionFactory`, Dapper und einfachen
Datenbankklassen. Es referenziert **keinen** Datenbanktreiber (weder SQLite noch Npgsql noch
SqlClient) — den Treiber wählt die Anwendung beim Start (siehe `src/Tabularasa.Api/Infrastructure/DatabaseSetup.cs`).

## Überblick der Dateien

| Datei | Aufgabe |
| --- | --- |
| `IDbConnectionFactory.cs` / `DbConnectionFactory.cs` | Öffnet Verbindungen für einen beliebigen ADO.NET-Provider und erkennt Unique-Constraint-Fehler. |
| `DbTransactionScope.cs` | Führt mehrere Repository-Aufrufe in einer gemeinsamen Datenbanktransaktion aus (`AcquireConnectionAsync`). |
| `SqlText.cs` | Die wenigen Dialekt-Unterschiede: Paging (`Page`), Groß-/Kleinschreibung (`Like`), Escaping (`Contains`). |
| `SqlMigrationRunner.cs` | Wendet `sql/migrations/*.sql` genau einmal an (SHA-256-Prüfung, Reihenfolge-Prüfung, Sperre bei Parallelstart, `GO`-Blöcke für SQL Server). |
| `WorkItemRepository.cs` | Referenz-Implementierung eines Dapper-Repositories. |
| `ReadOnlyDatabase.cs` | Lesezugriff auf eine Kopie eines Altbestands ohne Schreibmethoden. |
| `ReadOnlySql.cs` | Prüft dafür das SQL: lehnt alles ab, was mehr ist als ein einzelnes `SELECT` oder `WITH ... SELECT`. |

---

## So schreibe ich eine Abfrage

1. **Verbindung immer über `AcquireConnectionAsync` holen** — nicht direkt `OpenConnectionAsync`.
   Dadurch nimmt das Repository automatisch an einer laufenden `DbTransactionScope` teil und öffnet
   sonst wie gewohnt eine eigene Verbindung.
2. **Jeden Wert als Parameter übergeben**, niemals per String-Interpolation in SQL zusammensetzen.
3. **Private `Row`-Klasse mit Properties** (ohne Konstruktor) für das Dapper-Mapping verwenden:
   Datenbanken liefern für Ganzzahlen je nach Treiber `int` oder `long`, und Dapper konvertiert
   diese Typen nur beim Zuweisen an Properties zuverlässig. Danach explizit in Domänentypen abbilden.
4. **Optionale Filter als feste Bedingungen anhängen**, statt `WHERE (@Status IS NULL OR status = @Status)`:
   - Vermeidet untypisierte `NULL`-Parameter (`42P18: could not determine data type of parameter` in PostgreSQL).
   - Lässt Indizes wie `idx_work_items_status` sauber greifen.
5. **Textsuche und Paging über `SqlText`**: `SqlText.Like(connections.Dialect)` (`ILIKE` in PostgreSQL,
   `LIKE` in SQLite/SQL Server), `SqlText.Contains(text)` mit `ESCAPE '\'`, und `SqlText.Page(connections.Dialect)`.

```csharp
public sealed class ExampleRepository(IDbConnectionFactory connections)
{
    public async Task<IReadOnlyList<OrderSummary>> SearchAsync(
        string? text, PageRequest page, CancellationToken cancellationToken = default)
    {
        var conditions = new List<string>();
        var parameters = new DynamicParameters();
        parameters.Add("Offset", page.Offset, DbType.Int64);
        parameters.Add("Size", page.Size, DbType.Int32);

        if (!string.IsNullOrWhiteSpace(text))
        {
            var like = SqlText.Like(connections.Dialect);
            conditions.Add($"title {like} @Text ESCAPE '\\'");
            parameters.Add("Text", SqlText.Contains(text.Trim()), DbType.String);
        }

        var where = conditions.Count == 0 ? "" : $"WHERE {string.Join(" AND ", conditions)}";
        var sql = $"""
            SELECT id AS Id, title AS Title
            FROM orders
            {where}
            ORDER BY id
            {SqlText.Page(connections.Dialect)}
            """;

        await using var lease = await connections.AcquireConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await lease.Connection.QueryAsync<Row>(
            new CommandDefinition(sql, parameters, transaction: lease.Transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return [.. rows.Select(static r => new OrderSummary(Guid.Parse(r.Id), r.Title))];
    }

    private sealed class Row
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
    }
}
```

### Mehrere Schritte über zwei Repositories in einer Transaktion

Domain-Schnittstellen wie `IWorkItemRepository` kennen kein ADO.NET. Wenn zwei Repositories gemeinsam
erfolgreich sein oder gemeinsam zurückrollen sollen, umschließt der Aufrufer sie mit `DbTransactionScope.RunAsync`:

```csharp
var result = await DbTransactionScope.RunAsync<Result<WorkItem>>(connections, async (tx, ct) =>
{
    if (!await workItems.TryAddAsync(item, ct))
    {
        return AppError.Conflict("work_item.code_taken", "Code is already in use.");
    }

    await notes.AddAsync(item.Id, "Angelegt", ct);
    await tx.CommitAsync(ct);
    return item;
}, cancellationToken);
```

- Ohne `await tx.CommitAsync(ct)` — sowohl bei einer Exception als auch bei einem frühen `return AppError` —
  rollt die Transaktion beim Verlassen vollständig zurück.
- Verschachtelte `DbTransactionScope`-Aufrufe auf derselben `IDbConnectionFactory` schlagen sofort fehl,
  damit nicht unbemerkt zwei getrennte Verbindungen geöffnet werden.

### Lesen aus einem Altbestand (`ReadOnlyDatabase`)

Für eine Kopie einer alten Datenbank steht `ReadOnlyDatabase` bereit. Sie implementiert bewusst
**nicht** `IDbConnectionFactory` und bietet keine `ExecuteAsync`-Methode.

```csharp
var legacy = new ReadOnlyDatabase(SqlClientFactory.Instance, legacyConnectionString, SqlDialect.SqlServer);
var rows = await legacy.QueryAsync<LegacyRow>(
    "SELECT id AS Id, nummer AS Nummer FROM alte_auftraege WHERE aktiv = @Aktiv",
    new { Aktiv = 1 },
    cancellationToken);
```

**Ehrliche Grenze zwischen Datenbankrechten und C#-Code:**

- **Was die Datenbank selbst sichern muss (einzige echte Sicherheitsgrenze):**
  - **SQL Server:** eigener Login/User mit ausschließlich `db_datareader` bzw. `SELECT` auf den benötigten
    Tabellen/Views (kein `db_datawriter`, kein `db_ddladmin`, kein `EXECUTE` auf Schreibprozeduren).
    SQL Server kennt **keine** Sitzungs-Einstellung für „nur lesen“ (`ApplicationIntent=ReadOnly` routet nur
    Availability-Group-Replikate und verhindert auf einem Einzelserver keine Schreibbefehle).
  - **PostgreSQL:** eigene Rolle mit ausschließlich `CONNECT`, `USAGE`, `SELECT` (oder `pg_read_all_data`)
    und `ALTER ROLE <reader> SET default_transaction_read_only = on`.
  - **SQLite:** `Mode=ReadOnly` im Connection-String und Dateisystemrechte „nur lesen“ auf der Kopie.
- **Was `ReadOnlyDatabase` im Code erschwert (Sicherheitsnetz, kein Ersatz für Rechte):**
  - Trennt Lese- und Schreibpfad schon zur Compile-Zeit (kein `IDbConnectionFactory`, kein `ExecuteAsync`).
  - Setzt im Connection-String selbst eine schreibgeschützte Verbindung, wo die Datenbank das kennt:
    `Mode=ReadOnly` (SQLite) bzw. `Options=-c default_transaction_read_only=on` (PostgreSQL).
  - Prüft SQL vor dem Absenden: nur ein einzelnes `SELECT`- oder `WITH`-Statement, in dem weder `INSERT`,
    `UPDATE`, `DELETE`, `MERGE` noch `INTO` steht. Auf SQL Server braucht ein zweiter Befehl kein Semikolon
    (`SELECT 1 SHUTDOWN` sind zwei), deshalb sind dort auch die Wörter gesperrt, mit denen ein anderer Befehl beginnt
    (`EXEC`, `DROP`, `SET`, `USE` usw., Liste in `ReadOnlySql.SqlServerCommands`), und `NEXT VALUE FOR`. Hinweise wie
    `MERGE JOIN` und `OPTION (USE HINT (...))` sind erlaubt. Eine Spalte mit so einem Namen schreibst du als `[use]` oder `t.use`.
    `SqlServerSqlTests` baut dazu Tausende Abfragen, und Microsofts T-SQL-Parser entscheidet, welche zwei Befehle sind.
    Eine datenbankspezifische Funktion mit Nebeneffekt innerhalb eines `SELECT` kann ein Client-Check nicht
    vollständig ausschließen — genau deshalb bleiben die Datenbankrechte Pflicht.

---

## So füge ich eine Migration hinzu

1. **Neue Datei mit der nächsten freien Nummer** unter `sql/migrations/` anlegen, z. B. `003_work_item_notes.sql`.
2. **Bestehende Migrationsdateien niemals nachträglich ändern.** `SqlMigrationRunner` speichert den
   SHA-256-Hash (mit normalisierten `\n`-Zeilenenden) in `schema_migrations` und bricht bei Abweichung ab.
3. **Keine Datei mit kleinerer Nummer nachreichen.** Ist z. B. `003_...sql` bereits angewendet und
   kommt später `002_...sql` aus einem alten Zweig dazu, verweigert `SqlMigrationRunner` den Lauf,
   bevor irgendeine neue Migration ausgeführt wird.
4. **Portables Standard-SQL schreiben**, solange die Zieldatenbank offen ist (`VARCHAR`, `INT`, `CREATE TABLE`,
   `CREATE INDEX`, `ALTER TABLE ... ADD`).
   - Werden später SQL-Server-spezifische Skripte mit `GO`-Trennlinien nötig, zerlegt `SqlMigrationRunner`
     sie im Dialekt `SqlServer` automatisch an eigenständigen `GO`-Zeilen (nicht in Strings, `--`-Kommentaren,
     verschachtelten `/* ... */`-Kommentaren oder `[GO]`/`"GO"`-Bezeichnern).
5. **Parallelstart ist abgesichert:** Starten zwei Instanzen gleichzeitig, wendet genau eine die ausstehenden
   Migrationen an; die andere wartet und sieht danach alle als erledigt:
   - SQLite: `PRAGMA busy_timeout = 30000` + `BEGIN IMMEDIATE` + `SAVEPOINT` pro Datei.
   - PostgreSQL: `pg_advisory_lock(hashtextextended('tabularasa_schema_migrations:' || COALESCE(current_schema(), ''), 0))`.
   - SQL Server: `sp_getapplock` / `sp_releaseapplock` (`@LockOwner = N'Session'`).
6. **Testdaten unter `sql/seed/`** bleiben rein synthetisch und idempotent (`INSERT ... SELECT ... WHERE NOT EXISTS`).

---

## So wechsle ich die Datenbank

### Zur Laufzeit (`Tabularasa.Api`)

In `appsettings.json`, User Secrets oder Umgebungsvariablen nur zwei Werte umstellen (`Domain`,
`Application` und `Tabularasa.Data` bleiben unverändert):

- **SQLite (Standard für Entwicklung ohne Container):**
  - `Database:Dialect` = `Sqlite`
  - `Database:ConnectionString` = `Data Source=tabularasa.local.db`
- **PostgreSQL:**
  - Container starten: `Copy-Item docker\.env.example docker\.env` und `podman compose --env-file docker\.env -f docker\compose.postgres.yml up -d`
  - `Database:Dialect` = `PostgreSql`
  - `Database:ConnectionString` = `Host=localhost;Port=5432;Database=tabularasa;Username=tabularasa;Password=LocalDev_Passw0rd!`
- **SQL Server:**
  - Container starten: `Copy-Item docker\.env.example docker\.env` und `podman compose --env-file docker\.env -f docker\compose.mssql.yml up -d`
  - Einmal die Datenbank anlegen, denn anders als bei PostgreSQL legt der Container sie nicht an:
    `podman exec tabularasa-mssql /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P 'LocalDev_Passw0rd!' -C -Q 'CREATE DATABASE tabularasa'`
  - `Database:Dialect` = `SqlServer`
  - `Database:ConnectionString` = `Server=localhost,1433;Database=tabularasa;User Id=sa;Password=LocalDev_Passw0rd!;TrustServerCertificate=True`

Die Zuordnung von `Database:Dialect` zum ADO.NET-Provider und zur Unique-Violation-Erkennung liegt an
genau einer Stelle: `src/Tabularasa.Api/Infrastructure/DatabaseSetup.cs`.

### In den Tests (`Tabularasa.Data.Tests`)

Dieselben Vertragstests laufen **immer** gegen SQLite (temporäre Datei pro Test) und zusätzlich gegen
PostgreSQL oder SQL Server, sobald die jeweilige Umgebungsvariable gesetzt ist. Ohne Variable erscheinen
diese Tests als `skipped` mit Hinweis auf den Variablennamen:

| Umgebungsvariable | Datenbank | Isolation pro Test |
| --- | --- | --- |
| *(keine)* | SQLite | Eigene temporäre `.sqlite`-Datei |
| `TABULARASA_TEST_POSTGRES` | PostgreSQL | Eigenes temporäres Schema (`t_<guid>`), am Ende `DROP SCHEMA ... CASCADE` |
| `TABULARASA_TEST_SQLSERVER` | SQL Server | Eigene temporäre Datenbank (`tabularasa_test_<guid>`), am Ende `DROP DATABASE` |

Beispiel (PowerShell):

```powershell
$env:TABULARASA_TEST_POSTGRES = "Host=localhost;Port=5432;Database=tabularasa;Username=tabularasa;Password=LocalDev_Passw0rd!"
dotnet test --project tests/Tabularasa.Data.Tests/Tabularasa.Data.Tests.csproj
```

Zusätzlich prüft `SqlServerSqlTests` alle Dateien unter `sql/migrations/`, `sql/seed/` sowie das für
SQL Server erzeugte SQL mit dem offiziellen T-SQL-Parser (`Microsoft.SqlServer.TransactSql.ScriptDom`,
SQL Server 2022) — auch auf Rechnern ohne SQL-Server-Container.

---

## Wo sich die Datenbanken unterscheiden

| Thema | SQLite | PostgreSQL | SQL Server |
| --- | --- | --- | --- |
| **Paging (`SqlText.Page`)** | `LIMIT @Size OFFSET @Offset` | `OFFSET @Offset ROWS FETCH NEXT @Size ROWS ONLY` | `OFFSET @Offset ROWS FETCH NEXT @Size ROWS ONLY` (erfordert `ORDER BY`) |
| **`LIKE` Groß-/Kleinschreibung (`SqlText.Like`)** | `LIKE` (ASCII case-insensitive) | `ILIKE` (`LIKE` ist case-sensitive!) | `LIKE` (folgt Datenbank-Collation, Standard CI) |
| **`LIKE`-Wildcards (`SqlText.Contains`)** | `%`, `_` (`\[` unter `ESCAPE '\'` = `[`) | `%`, `_` (`\[` unter `ESCAPE '\'` = `[`) | `%`, `_`, `[` (Zeichenklassen — `[` muss maskiert werden) |
| **`NULL`-Parameter in Filtern** | Unkritisch | Untypisiertes `NULL` kann `42P18` auslösen; `(@X IS NULL OR col = @X)` schadet Plänen -> Filter dynamisch aus festen Klauseln bauen | `(@X IS NULL OR col = @X)` verhindert Index-Seek -> Filter dynamisch aus festen Klauseln bauen |
| **Unique-Constraint-Fehler** | `SqliteException` ExtendedErrorCode `1555` / `2067` | `PostgresException` SqlState `23505` | `SqlException` Number `2601` / `2627` |
| **Fehler innerhalb einer Transaktion** | Transaktion bleibt nutzbar | **Achtung:** Jeder SQL-Fehler (auch ein abgefangenes `23505` in `TryAddAsync`) setzt die laufende Transaktion in den Zustand *aborted* (`25P02`) bis `ROLLBACK` (oder `SAVEPOINT`) | Transaktion bleibt meist offen (außer bei `XACT_ABORT ON` / schweren Fehlern) |
| **Skript-Trenner `GO`** | Kein T-SQL, nicht trennen | Kein T-SQL, nicht trennen | Trennt Batches; `SqlMigrationRunner` splittet eigenständige `GO`-Zeilen |
| **Migrationssperre** | `PRAGMA busy_timeout` + `BEGIN IMMEDIATE` + `SAVEPOINT` | `pg_advisory_lock` pro Schema | `sp_getapplock` (`@LockOwner = N'Session'`) |
| **Schreibschutz der Verbindung** | `Mode=ReadOnly` | `Options=-c default_transaction_read_only=on` | Kein solcher Schalter — Rechte des DB-Users sind allein maßgeblich |
| **Integer-/Datumstypen** | Alles dynamisch (`COUNT(*)` -> `long`) | `COUNT(*)` -> `bigint`/`long`; Datum/Guid hier portabel als `VARCHAR` | `COUNT(*)` -> `int`; Datum/Guid hier portabel als `VARCHAR` (bei Festlegung auf SQL Server ggf. später `UNIQUEIDENTIFIER`/`DATETIMEOFFSET`) |
