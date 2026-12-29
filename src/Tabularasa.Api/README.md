# Tabularasa.Api

ASP.NET Core Web-API (Controller, handgeschriebenes Mapping, Raw SQL mit Dapper, OpenAPI aus dem Build).

## Starten

Ohne weitere Einrichtung startet die API im Profil `Development` gegen eine lokale SQLite-Datei (`tabularasa.local.db`),
führt beim Start `sql/migrations/` und die synthetischen Testdaten aus `sql/seed/` aus und meldet Aufrufer fest als
`developer` (mit der Beispiel-Rolle `WorkItemAdmin`) an:

```powershell
dotnet run --project src/Tabularasa.Api
```

Die API hört laut `Properties/launchSettings.json` auf `http://localhost:5080`. Kurzprüfung:

- `GET http://localhost:5080/health` — antwortet `200 OK` mit `{"status":"Healthy"}`, wenn die Datenbank auf `SELECT 1` antwortet (sonst `503` als `ProblemDetails` ohne interne Details).
- `GET http://localhost:5080/api/work-items` — liefert die Seed-Einträge.
- `GET http://localhost:5080/openapi/v1.json` — OpenAPI-Dokument zur Laufzeit (wird außerdem bei jedem Build nach `openapi/tabularasa.json` geschrieben).

Tests ausführen:

```powershell
dotnet test --project tests/Tabularasa.Api.Tests
dotnet test --solution tabularasa.slnx
```

## Einstellen (User Secrets & Umgebung)

Zugangsdaten und Verbindungszeichenfolgen gehören **nie** ins Git-Repository. Die produktive Datenbank-Engine ist noch
**offen** (SQL Server, PostgreSQL oder eine andere Engine — `Sqlite`, `SqlServer` und `PostgreSql` sind bereits
verdrahtet, ein weiterer Provider ist eine Zeile in `Infrastructure/DatabaseSetup.cs`).

### Lokal in `Development` (User Secrets)

`<UserSecretsId>` ist in `Tabularasa.Api.csproj` bereits gesetzt (`tabularasa-api`). Zum Umstellen von SQLite auf eine
lokale Container- oder Testdatenbank:

```powershell
dotnet user-secrets set "Database:Dialect" "SqlServer" --project src/Tabularasa.Api
dotnet user-secrets set "Database:ConnectionString" "<Connection-String>" --project src/Tabularasa.Api
```

Alle gesetzten Secrets anzeigen oder löschen:

```powershell
dotnet user-secrets list --project src/Tabularasa.Api
dotnet user-secrets clear --project src/Tabularasa.Api
```

### Außerhalb von `Development` (`Production` / `Staging`)

Konfiguration über Umgebungsvariablen (doppelter Unterstrich ersetzt `:`) oder eine geschützte
`appsettings.Production.json` außerhalb von Git:

| Schlüssel | Umgebungsvariable | Bedeutung |
| --- | --- | --- |
| `Database:Dialect` | `Database__Dialect` | `Sqlite`, `SqlServer` oder `PostgreSql` |
| `Database:ConnectionString` | `Database__ConnectionString` | Pflicht; beim Start syntaktisch geprüft |
| `Database:MigrateAtStart` | `Database__MigrateAtStart` | Standard `false`; Migrationen im Betrieb bewusst ausführen |
| `Database:SeedAtStart` | `Database__SeedAtStart` | Muss außerhalb von `Development` `false` bleiben |

Fehlende oder ungültige Einstellungen brechen den Start sofort mit einer Meldung ab, die Schlüssel und Ort benennt.

### Anmeldung & Rechte

- **In `Development`:** fester Benutzer `developer` mit Rolle `WorkItemAdmin`.
- **Außerhalb von `Development`:** immer Windows-Anmeldung (`Negotiate`). Der Entwickler-Zugang ist dort nicht
  registriert und lässt sich auch über Konfiguration (`Authentication:DefaultScheme` usw.) nicht einschalten.
- **Beispiel-Policy:** `DELETE /api/work-items/{id}` verlangt die Policy `AuthPolicies.DeleteWorkItems` (Rolle
  `AuthRoles.WorkItemAdmin`). Unter Windows-Anmeldung prüft `RequireRole` die Windows-/AD-Gruppen — der echte
  Gruppenname ist noch **offen**.

## So kommt ein neuer Controller dazu

Dateien in dieser Reihenfolge anlegen bzw. ergänzen (Vorlage: `WorkItems`):

1. `sql/migrations/00N_<thema>.sql` — Schema anlegen (bestehende Migrationen nie ändern).
2. `src/Tabularasa.Domain/<Thema>.cs` und `I<Thema>Repository.cs` — Fachmodell mit `Check(...)` und Repository-Port (ohne DB-/Web-Pakete).
3. `src/Tabularasa.Data/<Thema>Repository.cs` — parametrisiertes Raw SQL mit Dapper über `IDbConnectionFactory`.
4. `src/Tabularasa.Application/<Thema>Service.cs` — Anwendungsfall mit `Result<T>` / `Page<T>` statt Exceptions für erwartete Fehler.
5. `src/Tabularasa.Contracts/<Thema>Contracts.cs` — schlanke Request-/Response-DTOs.
6. `src/Tabularasa.Api/ApiRoutes.cs` — Routen-Konstante (`api/<thema>`) ergänzen.
7. `src/Tabularasa.Api/Mapping/<Thema>Mapping.cs` — handgeschriebenes `ToDto` / `ToDomain`.
8. `src/Tabularasa.Api/Controllers/<Thema>Controller.cs` — dünner `[ApiController]`, delegiert an den Service, mappt Fehler mit `this.ToActionResult(error)`, deklariert `[ProducesResponseType<...>]` und bei Bedarf `[Authorize(Policy = ...)]`.
9. `src/Tabularasa.Api/Program.cs` — Repository und Service als Singleton registrieren.
10. `tests/Tabularasa.Api.Tests/<Thema>ApiTests.cs` (plus Domain-, Application- und Data-Tests) — der Build aktualisiert `openapi/tabularasa.json` automatisch; danach bei Bedarf den Kiota-Client (`src/Tabularasa.Client`) neu erzeugen.

## IIS oder Windows-Dienst (offene Frage)

Ob die API produktiv im **IIS** oder als **Windows-Dienst** (Kestrel direkt oder hinter einem Reverse-Proxy) läuft, ist
noch **offen** (siehe auch `docs/arc42/07-verteilung.md`).

**Was heute schon für beide Betriebsarten stimmt:**

- **Windows-Anmeldung (`Negotiate`):** `Microsoft.AspNetCore.Authentication.Negotiate` funktioniert direkt unter Kestrel
  (Windows-Dienst) und übergibt im IIS automatisch an die IIS-Windows-Authentifizierung (`IServerIntegratedAuth`).
- **Fehlerformat (`ProblemDetails` + `traceId`):** jede Antwort ab Status `400` ist `application/problem+json` mit
  `traceId`; außerhalb von `Development` gelangen weder Stacktraces noch SQL oder Verbindungszeichenfolgen nach außen.
  Client-Abbrüche (`RequestAborted`) werden nicht als Fehler protokolliert.
- **Protokollierung (`[LoggerMessage]`):** eine strukturierte Zeile pro Anfrage mit Methode, Route-Vorlage (ohne
  URL-Werte), Status, Dauer und Benutzer, ohne Inhalte — kompatibel mit Konsole, Datei, Event Log oder Log-Sammler.
- **Konfiguration & Startprüfung:** Standard-`IConfiguration` (Umgebungsvariablen / externe `appsettings.Production.json`)
  mit sofortigem Fehler beim Start, falls Einstellungen fehlen oder ungültig sind.
- **Health-Check (`/health`):** anonym erreichbar (`200` / `503` ohne Details) für IIS-Monitoring, Load-Balancer oder
  Dienst-Überwachung.
- **Zustandsloser Prozess:** kein lokaler Anwendungszustand im Arbeitsspeicher; Daten liegen ausschließlich in der Datenbank.

**Was erst nach der Entscheidung dazukommt:**

- **Bei IIS:** ASP.NET Core Hosting Bundle auf dem Server, Windows-Authentifizierung im IIS aktivieren (und bei Bedarf
  anonymen Zugriff für `/health` freigeben), `web.config` aus `dotnet publish`, HTTPS-Bindung im IIS sowie AppPool-Konto / SPN für Kerberos.
- **Bei Windows-Dienst:** Paket `Microsoft.Extensions.Hosting.WindowsServices` und `builder.Services.AddWindowsService()`
  ergänzen (bewusst noch nicht eingebaut), HTTPS-Zertifikat/Port in Kestrel (oder Reverse-Proxy mit `ForwardedHeaders`),
  Dienstkonto / SPN für Kerberos und Ziel für Log-Ausgaben (Datei / Windows Event Log) festlegen.
