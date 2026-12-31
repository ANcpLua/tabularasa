# Der erste Tag

Jeder Schritt steht für sich. Nach jedem hast du etwas in der Hand, auch wenn der nächste heute nicht mehr drankommt.
Die Schritte 1 bis 5 gehen ohne Zugang zum Git-Server; gepusht wird, wenn es ihn gibt.

## 0. Vorher fragen

- [ ] **„Darf ich hier selbst etwas installieren?“** `bootstrap.ps1` startet Installationen. Das soll niemanden überraschen, der die Rechner betreut.
- [ ] Wo liegt der alte Bestand, und darf ich ihn auf diesen Laptop kopieren?
- [ ] Darf eine KI ihn lesen? Was sie liest, geht an den Anbieter des Modells.

Dann die Vorlage auf den Laptop holen und von der öffentlichen Adresse trennen: [windows.md](windows.md), Abschnitt 1.

## 1. Der Laptop baut und testet

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\bootstrap.ps1 -DryRun   # zeigt nur, was fehlt
powershell -ExecutionPolicy Bypass -File .\scripts\bootstrap.ps1
dotnet test --solution tabularasa.slnx
```

Kein Admin, kein winget oder kein Internet? Dann [windows.md](windows.md), Abschnitt 2 und 3.

## 2. Den alten Bestand verstehen, ohne ihn anzufassen

```powershell
python scripts\inventar.py C:\pfad\zum\alten\bestand --out docs\ist-inventar\00-technik.md
```

Das liest nur. Danach weißt du, welche Projekte es gibt, was davon ohne Support läuft, warum es vermutlich nicht kompiliert, wo SQL aus Text
zusammengesetzt wird und wo die größten Brocken liegen. Die Datei enthält bis dahin ein [Beispiel](ist-inventar/00-technik.md) aus erfundenem Code.
Verbindungszeichenfolgen nennt der Bericht mit Ort und ohne Inhalt. **Er gehört trotzdem nur in das private Repository.**

Darf Claude Code den alten Code lesen (Abschnitt 0 zuerst), starte es im Ordner des alten Bestands ohne alles, was schreiben kann:

```powershell
cd C:\pfad\zum\alten\bestand
claude --restricted --tools "Read,Grep,Glob" --strict-mcp-config
```

**Anders als das Inventar schickt es, was es liest, an den Anbieter des Modells**, auch Kennwörter und Kundendaten, die in den Dateien
stehen. Dafür hat es keine Kommandozeile und kann nichts bearbeiten, und weder deine eigenen Einstellungen noch die aus dem alten Ordner
gelten. Was `git log` oder ein vorhandenes Build-Protokoll sagt, gibst du ihm selbst.

Ausprobiert am 31.12.2026 auf macOS mit Claude Code 2.1.358: Von 18 Schreibversuchen (Werkzeuge zum Bearbeiten, Befehle, Commit, Push, ein
Unteragent) kam keiner durch. Auf Windows ist es noch nicht ausprobiert. **Der Plan-Modus ersetzt das nicht:** Ist in der Sitzung
`bypassPermissions` freigeschaltet, führt Claude Code auch dort alle 18 ohne Nachfrage aus.

## 3. Fragen, die heute jemand beantworten kann

- [ ] Wenn der Stand im Repository nicht kompiliert: Was läuft dann gerade, und aus welchem Stand wurde das gebaut?
- [ ] Wer ruft die API auf (Web, Desktop, eine App am Handy), und welche Adressen davon dürfen nicht brechen?
- [ ] Welche Datenbank ist es, und welche Version? Gibt es eine Kopie ohne echte Kundendaten?
- [ ] Gibt es für die bezahlten Oberflächen-Pakete, die das Inventar nennt, noch eine Lizenz?
- [ ] Wie melden sich die Leute an? Wer darf löschen?
- [ ] Wo soll es laufen (IIS, Windows-Dienst, Container), und wer installiert dort .NET 10?
- [ ] Ist `nuget.org` von hier erreichbar? Gibt es schon einen Runner für den Git-Server?
- [ ] Welche Abläufe tun am meisten weh? Einer davon wird der erste neue Bereich.

## 4. Sehen, dass die Vorlage läuft

Zwei Fenster, ohne Docker und ohne Datenbankserver:

```powershell
dotnet run --project src/Tabularasa.Api     # http://localhost:5080/api/work-items
dotnet run --project src/Tabularasa.Web     # die Adresse steht in der Ausgabe
```

## 5. Den ersten eigenen Bereich anlegen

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

.NET 8 bekommt von Microsoft seit dem 10. November 2026 keine Sicherheitsupdates mehr, .NET 10 bis zum 14. November 2028. Die Zahlen und Quellen
stehen in [ADR-0005](arc42/adr/ADR-0005-dotnet-10.md).
