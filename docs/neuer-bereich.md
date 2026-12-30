# Neuen Fachbereich anlegen

Mit der `dotnet new`-Vorlage `bereich` legst du einen vollständigen Fachbereich nach dem
Vorbild von `WorkItem` an — ohne Dateien von Hand zu kopieren oder umzubenennen.

## 1. Einmalig installieren und Bereich anlegen

Im Wurzelordner der Lösung (`tabularasa.slnx`):

```powershell
dotnet new install ./templates
dotnet new bereich --name Kunde --plural Kunden
```

Für zusammengesetzte Namen verwende ASCII-PascalCase ohne Umlaute (`ae`/`oe`/`ue`/`ss` statt
`ä`/`ö`/`ü`/`ß`):

```powershell
dotnet new bereich --name WartungsVertrag --plural WartungsVertraege
```

| Eingabe | Typ / Klasse | Variable / Fehlercode | SQL-Tabelle | HTTP-Route |
| --- | --- | --- | --- | --- |
| `Kunde` / `Kunden` | `Kunde` / `KundenController` | `kunden` / `kunde.*` | `kunden` | `api/kunden` |
| `WartungsVertrag` / `WartungsVertraege` | `WartungsVertrag` / `WartungsVertraegeController` | `wartungsVertraege` / `wartungs_vertrag.*` | `wartungs_vertraege` | `api/wartungs-vertraege` |

Umlaute, ein kleiner Anfangsbuchstabe und SQL-Schlüsselwörter als Tabellenname (`Order`, `User`) werden abgelehnt, ohne eine Datei anzulegen.

## 2. Eine Zeile in `Program.cs` registrieren

`dotnet new bereich` gibt am Ende die genau eine Zeile aus, die in
`src/Tabularasa.Api/Program.cs` neben die übrigen Service-Registrierungen gehört:

```csharp
builder.Services.AddKunden();
```

Danach baut die Lösung ohne Warnungen und die Tests des neuen Bereichs laufen sofort:

```powershell
dotnet test --solution tabularasa.slnx
```

## 3. Was entsteht

| Schicht | Datei |
| --- | --- |
| Contracts | `src/Tabularasa.Contracts/<Name>Contracts.cs` |
| Domain | `src/Tabularasa.Domain/<Name>.cs`, `I<Name>Repository.cs` |
| Application | `src/Tabularasa.Application/<Name>Service.cs` |
| Data | `src/Tabularasa.Data/<Name>Repository.cs` |
| SQL-Migration | `sql/migrations/<YYYYMMDDHHmmss>_<plural_snake>.sql` |
| API | `src/Tabularasa.Api/Controllers/<Plural>Controller.cs`, `Mapping/<Name>Mapping.cs`, `<Plural>Registration.cs` |
| Tests | `tests/Tabularasa.Application.Tests/<Name>ServiceTests.cs`, `tests/Tabularasa.Data.Tests/<Name>RepositoryTests.cs`, `tests/Tabularasa.Api.Tests/<Plural>ApiTests.cs` |

**Migrations-Reihenfolge:** Die Vorlage erzeugt einen UTC-Zeitstempel (`YYYYMMDDHHmmss`, z. B.
`20261230091500_kunden.sql`). `SqlMigrationRunner` sortiert Dateinamen ordinal — alle
Zeitstempel (`2...`) laufen daher zuverlässig hinter `001_...` und `002_...`, ohne dass man
Nummern raten muss. Weitere Migrationen für den Bereich bekommen ebenfalls einen UTC-Zeitstempel.

## 4. In dieser Reihenfolge anpassen

Arbeite von innen nach außen; der Compiler zeigt dir bei jedem Schritt fehlende Stellen an:

1. **Felder & Regeln (Domain):** `src/Tabularasa.Domain/<Name>.cs` — Eigenschaften, Statuswerte,
   `Check(...)`, `Create(...)`, `Rehydrate(...)` und Zustandsübergänge (`CanMoveTo` / `MoveTo`).
   `I<Name>Repository.cs` für neue Suchfilter oder Abfragen ergänzen. Geprüft wird beim Anlegen und Ändern, **nicht beim Laden**
   (`Rehydrate`): Eine alte Zeile, die eine Regel von heute verletzt, soll in der Liste stehen, damit man sie reparieren kann.
2. **Anwendungsfälle (Application):** `src/Tabularasa.Application/<Name>Service.cs` — neue
   Parameter, Geschäftsregeln und stabile Fehlercodes (`<name_snake>.*`) als `Result<T>` zurückgeben.
3. **SQL & Repository (Data):** `sql/migrations/<Zeitstempel>_<plural_snake>.sql` (solange die
   Migration noch nicht auf einer geteilten Datenbank lief; sonst eine neue Migration mit neuem
   Zeitstempel anlegen) und `src/Tabularasa.Data/<Name>Repository.cs` (`SelectColumns`, `INSERT`,
   `UPDATE`, `Row`, `ToRow`, `ToDomain`). Das Vorbild speichert Zeit als ISO-Text (`VARCHAR(40)`, ein Datum entsprechend
   `VARCHAR(10)` mit `yyyy-MM-dd`), weil das in jeder Datenbank gleich ist und sich richtig sortiert. Steht die Datenbank fest,
   nimm ihre eigenen Typen (`date`, `datetimeoffset`).
4. **Contracts, Mapping & Controller (API):** `src/Tabularasa.Contracts/<Name>Contracts.cs`,
   `src/Tabularasa.Api/Mapping/<Name>Mapping.cs` und `Controllers/<Plural>Controller.cs`. Ein
   Build aktualisiert `openapi/tabularasa.json`; `.\scripts\update-client.ps1` erzeugt daraus den Client. Ein `DateOnly` heißt dort
   `Microsoft.Kiota.Abstractions.Date`.
5. **Tests in jeder Schicht:** `<Name>ServiceTests.cs`, `<Name>RepositoryTests.cs` und
   `<Plural>ApiTests.cs` an die echten Felder und Geschäftsregeln (`BR-xxx`) anpassen.

## Vorlage aktuell halten

`templates/bereich/` ist eine Kopie der WorkItem-Dateien. Hast du WorkItem verbessert, bekommt der nächste Bereich das auch:

```powershell
python scripts/build_template.py          # kopiert
python scripts/build_template.py --check  # Exit 1, wenn die Kopie veraltet ist
```

Die Migration der Vorlage (`MIGRATION_STAMP_work_items.sql`) wird von Hand gepflegt. Passt sie nicht mehr zum Repository, schlagen die Tests in
`tests/test_template.py` fehl: Sie legen in einer Kopie der Lösung zwei Bereiche an, bauen und testen sie.
