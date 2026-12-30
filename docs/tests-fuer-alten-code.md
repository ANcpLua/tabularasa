# Tests für alten Code, der keine hat

Wer alten Code umbaut, hält **zuerst** fest, was er heute tut — auch wenn das Ergebnis fachlich
falsch ist. Erst wenn dieser Charakterisierungstest grün steht, wird umgebaut.

`src/Tabularasa.Testing` bringt dafür vier kleine Werkzeuge ohne Fremdpaket (`net8.0` und `net10.0`):

| Werkzeug | Zweck |
| --- | --- |
| `Golden.Check(wert)` | Vergleicht Text oder JSON gegen `*.verified.*` neben dem Test. Fehlt die Datei oder weicht sie ab, wird der Test rot, schreibt `*.received.*` daneben und nennt die erste abweichende Zeile samt Übernahme-Befehl. Nimmt nie still an. |
| `Scrub.Volatile(text)` | Ersetzt Pfade, GUIDs, Daten und Dauern durch `<path_1>`, `<guid_1>`, `<date_1>`, `<duration_1>` — gleiche Werte gleich, damit Beziehungen sichtbar bleiben. Nur auf Wunsch: `Golden.Check(wert, scrub: true)`. Nimm es, wenn sich Werte bei jedem Lauf ändern, sonst fällt ein falsches Fälligkeitsdatum nicht auf. |
| `Combinations.Run(...)` | Schickt alle Kombinationen von 1–4 Eingabelisten durch eine Funktion und liefert eine Markdown-Tabelle (inkl. `THROWS Typ: Text`). |
| `DiffRun.AssertSame(...)` | Lässt Alt und Neu mit denselben Eingaben laufen und meldet nur die Unterschiede (sync und `AssertSameAsync`). |

---

## Ausgangslage (Vorher)

Typische Alt-Klasse: öffnet im Konstruktor eine Datenbankverbindung, liest `DateTime.Now` und ruft
statische Helfer direkt auf. Ein direkter Test explodiert schon bei `new`:

```csharp
class LegacyOrderPricer(string connectionString) : IDisposable
{
    private readonly IDbConnection _connection = LegacyDatabase.Open(connectionString);

    public decimal PriceFor(string customerCode, decimal netAmount)
    {
        var discountPercent = LegacyDatabase.ReadDiscountPercent(_connection, customerCode);
        var isWeekend = DateTime.Now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var discounted = netAmount * (1m - discountPercent / 100m);
        var result = isWeekend ? discounted + LegacyConfig.WeekendFee : discounted;
        var rounded = Math.Round(result, 2, MidpointRounding.AwayFromZero);
        LegacyAudit.Record(customerCode, rounded);
        return rounded;
    }

    public void Dispose() => _connection.Dispose();
}
```

Alle folgenden Vorher-/Nachher-Fassungen kompilieren und laufen als Tests in
[tests/Tabularasa.Testing.Tests/LegacySeamsTests.cs](../tests/Tabularasa.Testing.Tests/LegacySeamsTests.cs).

---

## Drei Handgriffe — vom geringsten zum größten Risiko

### 1. Rechenkern als `internal static` herausziehen *(geringstes Risiko)*

**Wann:** Sobald überhaupt Geschäftslogik in der Methode steckt. Kein Konstruktor und kein Aufrufer
wird angefasst.

**Nachher** (die Werte aus DB, Uhr und Statik werden zu Parametern):

```csharp
public decimal PriceFor(string customerCode, decimal netAmount)
{
    var discountPercent = LegacyDatabase.ReadDiscountPercent(_connection, customerCode);
    var rounded = Calculate(netAmount, discountPercent, DateTime.Now, LegacyConfig.WeekendFee);
    LegacyAudit.Record(customerCode, rounded);
    return rounded;
}

internal static decimal Calculate(decimal netAmount, decimal discountPercent, DateTime now, decimal weekendFee)
{
    var isWeekend = now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
    var discounted = netAmount * (1m - discountPercent / 100m);
    var result = isWeekend ? discounted + weekendFee : discounted;
    return Math.Round(result, 2, MidpointRounding.AwayFromZero);
}
```

**Erster Test** (ohne `new`, sofort mit vielen Kombinationen gegen Golden-Datei):

```csharp
var table = Combinations.Run(
    [0m, 100m, 99.99m], [0m, 10m], [weekday, weekend],
    static (net, discount, now) => Step1LegacyOrderPricer.Calculate(net, discount, now, weekendFee: 5m));
Golden.Check(table);
```

### 2. `protected`-Konstruktor + `protected virtual`-Nahtstellen *(mittleres Risiko)*

**Wann:** Wenn nicht nur die Rechnung, sondern der ganze Ablauf von `PriceFor` (DB-Lesen, Uhr,
Audit-Aufruf) ohne Datenbank getestet werden soll. Bestehende Aufrufer bleiben unverändert.

**Wichtig:** Nie eine `virtual`-Methode aus dem Konstruktor aufrufen (Compiler-Fehler `CA2214` und
uninitialisierte Felder). Stattdessen bekommt die Test-Unterklasse einen eigenen `protected`-Konstruktor.

**Nachher:**

```csharp
class LegacyOrderPricer : IDisposable
{
    private readonly IDbConnection? _connection;

    public LegacyOrderPricer(string connectionString) => _connection = LegacyDatabase.Open(connectionString);
    protected LegacyOrderPricer() { }

    public decimal PriceFor(string customerCode, decimal netAmount)
    {
        var discountPercent = ReadDiscountPercent(customerCode);
        var rounded = Calculate(netAmount, discountPercent, CurrentTime(), WeekendFee());
        RecordAudit(customerCode, rounded);
        return rounded;
    }

    protected virtual decimal ReadDiscountPercent(string customerCode) =>
        LegacyDatabase.ReadDiscountPercent(_connection!, customerCode);
    protected virtual DateTime CurrentTime() => DateTime.Now;
    protected virtual decimal WeekendFee() => LegacyConfig.WeekendFee;
    protected virtual void RecordAudit(string customerCode, decimal total) =>
        LegacyAudit.Record(customerCode, total);

    public void Dispose() => _connection?.Dispose();
}
```

**Test-Unterklasse** (nur im Testprojekt; keine echte DB, kein globaler Zustand):

```csharp
sealed class TestableOrderPricer(decimal discountPercent, DateTime now, decimal weekendFee) : LegacyOrderPricer
{
    public List<(string Customer, decimal Price)> AuditLog { get; } = [];
    protected override decimal ReadDiscountPercent(string customerCode) => discountPercent;
    protected override DateTime CurrentTime() => now;
    protected override decimal WeekendFee() => weekendFee;
    protected override void RecordAudit(string customerCode, decimal total) => AuditLog.Add((customerCode, total));
}
```

### 3. Konstruktor-Kette + `TimeProvider` & Abhängigkeiten *(gezielter Umbau)*

**Wann:** Erst wenn Tests aus Schritt 1 oder 2 das Verhalten absichern und die Klasse für den Neubau
oder einen direkten Alt-gegen-Neu-Vergleich sauber (`sealed`, ohne Vererbung) werden soll.

**Nachher** (der alte Konstruktor leitet weiter, bis der letzte Alt-Aufrufer weg ist):

```csharp
sealed class LegacyOrderPricer : IDisposable
{
    private readonly IDbConnection? _connection;
    private readonly Func<string, decimal> _readDiscount;
    private readonly TimeProvider _clock;
    private readonly decimal _weekendFee;
    private readonly Action<string, decimal> _recordAudit;

    public LegacyOrderPricer(string connectionString)
        : this(LegacyDatabase.Open(connectionString), TimeProvider.System, LegacyConfig.WeekendFee, LegacyAudit.Record) { }

    private LegacyOrderPricer(IDbConnection connection, TimeProvider clock, decimal weekendFee, Action<string, decimal> recordAudit)
        : this(code => LegacyDatabase.ReadDiscountPercent(connection, code), clock, weekendFee, recordAudit) =>
        _connection = connection;

    internal LegacyOrderPricer(Func<string, decimal> readDiscount, TimeProvider clock, decimal weekendFee, Action<string, decimal> recordAudit)
    {
        _readDiscount = readDiscount;
        _clock = clock;
        _weekendFee = weekendFee;
        _recordAudit = recordAudit;
    }

    public decimal PriceFor(string customerCode, decimal netAmount)
    {
        var rounded = Calculate(netAmount, _readDiscount(customerCode), _clock.GetLocalNow().DateTime, _weekendFee);
        _recordAudit(customerCode, rounded);
        return rounded;
    }

    public void Dispose() => _connection?.Dispose();
}
```

**Alt gegen Neu prüfen:** `DiffRun.AssertSame(cases, oldFunc, newFunc)` lässt Schritt 2 und Schritt 3
(oder später den Clean-Room-Dienst) über dieselben Eingaben laufen und meldet nur echte Abweichungen.

---

## Was offen bleibt

- Welche Datenbank im Altbestand läuft (z. B. SQL Server, PostgreSQL, ODBC oder dateibasiert) und ob
  Verbindungen dort statisch oder pro Instanz gehalten werden, ist offen. Die drei Handgriffe hängen
  nicht vom Datenbank-Treiber ab und funktionieren genauso für Dateisystem, HTTP oder Registry.
- Nach dem Umbau werden die temporären `*.received.*`-Dateien nicht eingecheckt; nur die geprüften
  `*.verified.*`-Dateien gehören ins Repository.
