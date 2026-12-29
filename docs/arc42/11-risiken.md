# arc42 11 — Risiken & technische Schulden

Bekannte Risiken zu Projektbeginn, damit sie aktiv gesteuert werden statt erst bei der Abnahme
aufzufallen:

| ID | Risiko | Auswirkung | Gegenmaßnahme | Status |
| --- | --- | --- | --- | --- |
| `R-01` | Versteckte Geschäftsregeln in unkompilierbarem Altcode / kompilierten DLLs | Fachliche Lücken beim Neubau | Read-only-Inventar (`docs/ist-inventar/`) + `ref assembly`/`ref layers` + `.xaml`-Inventur + gemeinsame Abnahme jeder `BR-xxx` | Aktiv |
| `R-02` | Abweichender SQL-Dialekt zwischen lokaler Test-DB und Ziel-DB | Queries laufen lokal, brechen in Ziel-DB | Echte Ziel-Engine im lokalen Podman-/Docker-Container testen, sobald Engine feststeht; Dialekt-Spezifika explizit kapseln | Aktiv |
| `R-03` | Scope Creep durch 1:1-Nachbau alter Desktop-/WPF-Komfortfunktionen | Zeitverlust bei marginalem Nutzen | Jede alte Funktion in `03-workflows.md` explizit bewerten (`Übernehmen` / `Neu denken` / `Weglassen`) | Aktiv |
| `R-04` | Kein bestehender CI-/Test- oder Review-Prozess im Umfeld | Regressionen landen unbemerkt auf `main` | Ab Commit 1: `TreatWarningsAsErrors=true`, `MSTest`, Windows-Host-Runner + strenger Forgejo-Reviewer | Geplant |
| `R-05` | Kommerzielle Drittanbieter-Abhängigkeiten aus dem Altbestand | Fehlende Lizenzen brechen Builds | Null kommerzielle UI-/ORM-Pakete im Neubau; getrennte saubere `.slnx`-Solution | Aktiv |

## Technische Schulden

Aktuell `0` (grüne Wiese). Jede bewusst eingegangene Abkürzung wird hier mit Datum, Grund und
Rückzahlungs-Trigger eingetragen — nicht still im Code versteckt.

## Morgen klären

- [ ] **Welche Alt-Schnittstellen (ERP, Dateien, Druck, Export) müssen ab Release `0.1.0` laufen, welche erst später?**
- [ ] **Gibt es eine harte Deadline oder einen Pilot-Anwenderkreis für den ersten Produktiv-Durchstich?**
