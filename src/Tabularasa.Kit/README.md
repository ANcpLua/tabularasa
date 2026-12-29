# Tabularasa.Kit

Kleine, paketfreie Helfer-Bibliothek für `net8.0` und `net10.0` (10 Top-Level-Typen, 12 exportierte öffentliche Typen
inklusive `Result<T>.Success` und `Result<T>.Failure`). Keine externen NuGet-Pakete, keine Abhängigkeit auf Web, UI
oder eine bestimmte Datenbank.

## Ich will … → nimm …

| Ich will … | Nimm … | Beispiel (eine Zeile) |
| --- | --- | --- |
| Erwarteten Fehler statt Exception zurückgeben | `Result<T>` / `AppError` | `return AppError.NotFound("item.missing", $"Item {id} not found.");` |
| Beide Seiten eines `Result<T>` erzwingen | `Result<T>.Match` | `return result.Match(static v => Ok(v), e => this.ToActionResult(e));` |
| Erfolgsfall umwandeln, Fehler durchreichen | `Result<T>.Map` / `MapAsync` | `var dto = itemResult.Map(static item => item.ToDto());` |
| Mehrere Schritte verketten, die fehlschlagen können | `Result<T>.Bind` / `BindAsync` | `var saved = parsed.BindAsync(v => SaveAsync(v, ct));` |
| Validierungsfehler für ein Feld erzeugen | `Result.FieldError` | `return Result.FieldError("Amount", "Amount must be positive.");` |
| Mehrere Feldprüfungen zu einem Fehler bündeln | `Result.Validate` | `return Result.Validate(() => new Line(c!, q), ("Code", errC), ("Qty", errQ));` |
| 2–4 `Result<T>` prüfen und alle Feldfehler sammeln | `Result.Combine` | `return Result.Combine(amount, date, qty, static (a, d, q) => new Line(a, d, q));` |
| Eine Liste von `Result<T>` gesammelt prüfen | `Result.Collect` | `Result<IReadOnlyList<Line>> all = Result.Collect(parsedRows);` |
| Seitenanfrage begrenzen (ohne Offset-Überlauf) | `PageRequest` / `Page<T>` | `var page = new PageRequest(number, size);` |
| Alttext säubern (Leerzeichen, Steuerzeichen, leer = `null`) | `TextInput.Clean` | `string? name = TextInput.Clean(rawCell);` |
| Eindeutige Zahl lesen (rechnerunabhängig, rät nie) | `TextInput.ParseDecimal` | `Result<decimal> amount = TextInput.ParseDecimal("1.234,56", "Amount");` |
| Zahl mit ausdrücklich deutschem Format lesen | `TextInput.ParseDecimalGerman` | `Result<decimal> amount = TextInput.ParseDecimalGerman("1.234", "Amount");` |
| Zahl mit ausdrücklich invariantem Format lesen | `TextInput.ParseDecimalInvariant` | `Result<decimal> amount = TextInput.ParseDecimalInvariant("1.234", "Amount");` |
| Ganze Zahl ohne Tausender-Raten lesen | `TextInput.ParseInt` / `ParseLong` | `Result<int> qty = TextInput.ParseInt(row[2], "Quantity");` |
| Eindeutiges Datum lesen (ISO oder `dd.MM.yyyy`) | `TextInput.ParseDate` | `Result<DateOnly> date = TextInput.ParseDate("31.12.2026", "BookingDate");` |
| Datum in bekanntem Altformat lesen | `TextInput.ParseDateExact` | `Result<DateOnly> date = TextInput.ParseDateExact("01/02/2026", "dd/MM/yyyy", "Date");` |
| ISO-Zeitstempel nur mit expliziter Zeitzone lesen | `TextInput.ParseDateTimeOffset` | `Result<DateTimeOffset> ts = TextInput.ParseDateTimeOffset("2026-12-31T14:30:00+01:00");` |
| Geld mit ausdrücklicher Rundungsregel runden | `Money.Round` | `var gross = Money.Round(net * 1.20m, MidpointRounding.AwayFromZero);` |
| Betrag gleichmäßig ohne Cent-Verlust aufteilen | `Money.Allocate(total, parts)` | `decimal[] installments = Money.Allocate(100.00m, 3);` |
| Betrag nach Gewichten ohne Cent-Verlust verteilen | `Money.Allocate(total, weights)` | `decimal[] shares = Money.Allocate(10.00m, [10m, 20m, 30m]);` |
| CSV nach RFC 4180 zeilenweise streamen | `Csv.Read` / `Csv.ReadAsync` | `await foreach (var row in Csv.ReadAsync(reader, ';', ct)) { ... }` |
| Async-Stream in feste Blöcke teilen (`net8.0` + `net10.0`) | `Chunked` | `await foreach (var block in rows.Chunked(100, ct)) { ... }` |
| Parallel verarbeiten mit begrenztem Speicher in Reihenfolge | `SelectParallelOrdered` | `await foreach (var res in blocks.SelectParallelOrdered(4, ImportAsync, ct)) { ... }` |
| Parallel verarbeiten in Fertigstellungsreihenfolge | `SelectParallel` | `await foreach (var res in blocks.SelectParallel(4, ImportAsync, ct)) { ... }` |

## Öffentliche Typen (12 exportierte Typen)

- `AppError.cs`: `ErrorKind`, `AppError`
- `Page.cs`: `PageRequest`, `Page<T>`
- `Result.cs`: `Result<T>` (mit `Success`, `Failure`), `Result`
- `TextInput.cs`: `TextInput`
- `Money.cs`: `Money`
- `Csv.cs`: `Csv`
- `ParallelAsyncExtensions.cs`: `ParallelAsyncExtensions`

## Aus der Quelle bewusst weggelassen

Geprüft wurden alle Dateien aus `ANcpLua.Roslyn.Utilities` (MIT) entlang von drei Fragen: Braucht es eine
Geschäftsanwendung? Kann .NET 8/10 das schon selbst? Geht es kürzer?

- **Roslyn, Analyzer, Generatoren & Matching** (`Analyzers/*`, `Matching/*`, `Models/*`, `*SymbolExtensions*`,
  `*OperationExtensions*`, `*Syntax*`, `DiagnosticFlow`, `CodeGeneration`, `TypeCache`, `ConvertExtensions`,
  `StringExtensions.Identifiers/TypeNames/Quoting/Hashing`): reine Compiler-/Generator-Helfer, kein Laufzeitbedarf.
- **Guard-Klassen & netstandard2.0-Polyfills** (`Guard*.cs`, `Polyfills/*`, `HashCombiner`, `ValueStringBuilder`,
  `ReadOnlyCollection`, `ReadOnlyDictionary`): .NET 8/10 bietet `ArgumentNullException.ThrowIfNull`,
  `ArgumentOutOfRangeException.ThrowIf...`, `ArgumentException.ThrowIfNullOrWhiteSpace`, `HashCode.Combine`,
  `TimeProvider`, `UnreachableException`, `Index`/`Range` und Collection-Ausdrücke direkt an.
- **Überflüssige Collection-/String-/Span-Wrapper** (`EnumerableExtensions*.cs`, `ListExtensions.cs`,
  `DictionaryExtensions.cs`, `SpanExtensions.cs`, `NullableExtensions.cs`, `StringComparisonExtensions.cs`,
  `StringExtensions.Lines.cs`, `FormattingExtensions.cs`, `DelegateDisposable.cs`, `Delta.cs`, `ObjectExtensions.cs`,
  `ValueTupleExtensions.cs`, `WeakReferenceExtensions.cs`, `ReaderWriterLockSlimExtensions.cs`):
  .NET 8/10 hat `Enumerable.Chunk`, `MinBy`/`MaxBy`, `OfType`, `MemoryExtensions.EnumerateLines`,
  `string.ReplaceLineEndings`, `string.Equals(..., StringComparison.Ordinal*)`, `?.`/`??` und `[]`; für `net10.0`
  kommt zusätzlich `System.Linq.AsyncEnumerable` (`ToArrayAsync`/`ToListAsync`/`Chunk`) hinzu. Aus
  `AsyncSequenceExtensions.cs` wurde nur `Chunked` übernommen (mit vorangestellter Argumentprüfung und kollisionsfrei
  für `net8.0` + `net10.0`).
- **Try-Parser ohne Mehrdeutigkeitsschutz** (`TryExtensions.cs`, `TryResult.cs`): parsen nur mit `InvariantCulture`
  und liefern `T?` statt `Result<T>`; durch `TextInput` mit ausdrücklicher Ablehnung mehrdeutiger Werte ersetzt.
- **SQL- und ADO.NET-Helfer** (`Data/DataReaderExtensions.cs`, `Data/SqlLikeEscape.cs`, `Data/SqlIdentifier.cs`):
  Das Projekt nutzt Dapper statt rohem `IDataReader`, `Tabularasa.Data.SqlText.Contains` deckt `LIKE`-Escaping (inkl.
  `[` für SQL Server) bereits ab, und `SqlIdentifier.Quote` verwendet nur doppelte Anführungszeichen (passt bei
  unbekannter Ziel-Datenbank nicht pauschal zu SQL Server `[...]`).
- **Sicherheit, HTTP, Caching, Telemetrie & Formatierung** (`Security/*`, `Encoding/Base64Url.cs`,
  `Http/BearerHeader.cs`, `Web/QueryString.cs`, `Ids/ShortId.cs`, `Caching/ExpiringCache.cs`, `Time/TimeConversions.cs`,
  `Text/ByteSize.cs`, `Text/EnvConfig.cs`, `Text/MarkdownText.cs`, `OTel/*`, `Contexts/*`):
  `SHA256.HashData`, `CryptographicOperations.FixedTimeEquals` und `Guid.CreateVersion7` bringt .NET mit; die API
  nutzt Windows-Negotiate, `IConfiguration` und den generierten Kiota-Client; `ExpiringCache` liest direkt
  `DateTimeOffset.UtcNow` statt `TimeProvider` und wird ohne konkreten Bedarf nicht auf Vorrat aufgenommen.
