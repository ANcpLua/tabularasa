# Der erste Tag

Jeder Schritt steht für sich. Nach jedem hast du etwas in der Hand, auch wenn der nächste heute nicht mehr drankommt.

## 1. Der Laptop baut und testet (30 Minuten)

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\bootstrap.ps1 -DryRun   # zeigt nur, was fehlt
powershell -ExecutionPolicy Bypass -File .\scripts\bootstrap.ps1
dotnet test --solution tabularasa.slnx
```

Kein Admin, kein winget oder kein Internet? Dann [windows.md](windows.md), Abschnitt 2 und 3.

## 2. Sehen, dass es läuft (5 Minuten)

Zwei Fenster, ohne Docker und ohne Datenbankserver:

```powershell
dotnet run --project src/Tabularasa.Api     # http://localhost:5080/api/work-items
dotnet run --project src/Tabularasa.Web     # die Adresse steht in der Ausgabe
```

## 3. Den alten Bestand verstehen, ohne ihn anzufassen (1 Minute, dann lesen)

```powershell
python scripts\inventar.py C:\pfad\zum\alten\bestand --out docs\ist-inventar\00-technik.md
```

Das liest nur. Danach weißt du, welche Projekte es gibt, was davon ohne Support läuft, warum es vermutlich nicht kompiliert, wo SQL aus Text
zusammengesetzt wird und wo die größten Brocken liegen. So sieht das Ergebnis aus: [Beispiel](ist-inventar/00-technik.md).
Verbindungszeichenfolgen nennt der Bericht mit Ort und ohne Inhalt. **Der Bericht gehört trotzdem nur in das private Repository.**

## 4. Fragen, die heute jemand beantworten kann

- [ ] Welche Datenbank ist es, und welche Version? Gibt es eine Kopie ohne echte Kundendaten?
- [ ] Wie melden sich die Leute an: Windows-Anmeldung oder etwas anderes? Wer darf löschen?
- [ ] Wo soll es laufen (IIS, Windows-Dienst, Container), und wer installiert dort .NET 10?
- [ ] Ist `nuget.org` von den Rechnern und vom Runner aus erreichbar?
- [ ] Welche Abläufe tun am meisten weh? Einer davon wird der erste neue Bereich.

## 5. Den ersten eigenen Bereich anlegen (10 Minuten)

```powershell
dotnet new install ./templates
dotnet new bereich --name Kunde --plural Kunden
```

Eine Zeile in `Program.cs` dazu (der Befehl gibt sie aus), `dotnet test`, fertig: Controller, Service, SQL, Mapper und Tests stehen. Weiter in
[neuer-bereich.md](neuer-bereich.md).

## 6. Bevor du alten Code änderst

Erst festhalten, was er heute tut, dann umbauen: [tests-fuer-alten-code.md](tests-fuer-alten-code.md). Wer lieber Python schreibt, prüft die
neue API von außen und vergleicht sie mit der alten: [tools/blackbox](../tools/blackbox/README.md).

## Wenn jemand fragt, warum .NET 10

.NET 8 bekommt seit dem 10. November 2026 keine Sicherheitsupdates mehr, .NET 10 bis zum 14. November 2028. Die Zahlen und Quellen stehen in
[ADR-0005](arc42/adr/ADR-0005-dotnet-10.md).
