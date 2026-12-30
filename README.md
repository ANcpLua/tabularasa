# tabularasa

Startvorlage für eine neue Geschäftsanwendung neben einem alten Bestand: **.NET 10, ASP.NET Core mit
Controllern, rohes SQL mit Dapper, C#-Client aus OpenAPI, Blazor**. Kein Entity Framework, keine bezahlten Pakete, kein Docker-Zwang.

**Heute ist der erste Tag? Dann [docs/erster-tag.md](docs/erster-tag.md).**

## In fünf Minuten

```powershell
dotnet test --solution tabularasa.slnx
dotnet run --project src/Tabularasa.Api     # http://localhost:5080/api/work-items, mit SQLite in einer Datei
dotnet run --project src/Tabularasa.Web     # in einem zweiten Fenster
```

Es braucht das .NET SDK 10 oder neuer und Python 3.11 für die Werkzeuge. Fehlt etwas, hilft `scripts\bootstrap.ps1` ([docs/windows.md](docs/windows.md)).

## Was ich will, und wo es steht

| Ich will ... | Hier |
| --- | --- |
| einen neuen Controller mit Service, SQL, Mapper und Tests | `dotnet new bereich` ([Anleitung](docs/neuer-bereich.md)) |
| wissen, was im alten Bestand steckt, ohne ihn zu ändern | `python scripts\inventar.py <Ordner>` ([Beispiel](docs/ist-inventar/00-technik.md)) |
| alten Code ändern, der keine Tests hat | [docs/tests-fuer-alten-code.md](docs/tests-fuer-alten-code.md) |
| eine Abfrage oder Migration schreiben, die Datenbank wechseln | [src/Tabularasa.Data](src/Tabularasa.Data/README.md) |
| Zahlen, Daten, CSV aus alten Dateien lesen, Geld runden | [src/Tabularasa.Kit](src/Tabularasa.Kit/README.md) |
| Anmeldung, Rechte, Einstellungen der API | [src/Tabularasa.Api](src/Tabularasa.Api/README.md) |
| den Client neu erzeugen, nachdem sich die API geändert hat | `scripts\update-client.ps1` |
| die API von außen prüfen, mit Python | [tools/blackbox](tools/blackbox/README.md) |
| ohne Internet arbeiten | `scripts\pakete.ps1` ([Anleitung](docs/windows.md)) |
| begründen, warum .NET 10 | [ADR-0005](docs/arc42/adr/ADR-0005-dotnet-10.md) |

## Aufbau

```text
Tabularasa.Contracts     was über HTTP geht (records)
Tabularasa.Domain        Fachregeln, keine Pakete, kein SQL, kein HTTP
Tabularasa.Application   Anwendungsfälle; erwartete Fehler sind Result<T> und keine Exception
Tabularasa.Data          rohes SQL mit Dapper, Migrationen, Transaktionen
Tabularasa.Api           Controller, Abbildung auf Contracts, Anmeldung, Fehlerantworten
Tabularasa.Client        von Kiota erzeugt, für .NET 8 und .NET 10
Tabularasa.Web           Blazor, kennt nur den Client
Tabularasa.Kit           Helfer ohne Pakete, für .NET 8 und .NET 10
Tabularasa.Testing       Vergleich mit festgehaltenen Ergebnissen, für alten Code
```

`WorkItem` ist das Vorbild: Jede Schicht hat genau eine Datei dafür, und `dotnet new bereich` macht daraus den nächsten Bereich.

## Regeln

- **Nichts Privates auf ein öffentliches Repository.** Nach dem Klonen zuerst `origin` auf das eigene private Forgejo legen; `scripts\bootstrap.ps1` sperrt
  den Push zur Vorlage. Das Inventar und alles, was aus dem alten Bestand kommt, bleibt dort.
- **Der alte Bestand wird nur gelesen.** Fachliches Inventar in `docs/ist-inventar/` (Fragen dafür: [workflows/discovery-prompt.md](workflows/discovery-prompt.md)),
  das Zielbild in [docs/arc42](docs/arc42/README.md).
- **Agenten** lesen [GEMINI.md](GEMINI.md) oder [CLAUDE.md](CLAUDE.md), der Reviewer in der CI [REVIEW.md](REVIEW.md).
- **Versionen:** `python scripts/release.py --status` sagt, ob eine fällig ist ([docs/git-instructions.md](docs/git-instructions.md)).

## Was geprüft ist, und was nicht

Am 2026-12-30 gelaufen: alle Tests mit SDK 11.0.101 auf macOS und mit SDK 10.0.405 auf Linux; die Datenschicht gegen SQLite, PostgreSQL 17 und SQL Server 2022;
die ganze API auf SQL Server, geprüft von `tools/blackbox`.

**Nicht geprüft:** ein echtes Windows, eine Windows-Anmeldung in einer Domäne, ein Runner. Die eigene Datenbank prüfst du so (sie legt je Test eine Testdatenbank an und
löscht sie wieder, das Konto braucht das Recht dazu):

```powershell
$env:TABULARASA_TEST_SQLSERVER = "Server=...;Integrated Security=true;TrustServerCertificate=true"
dotnet test --project tests/Tabularasa.Data.Tests/Tabularasa.Data.Tests.csproj
```
