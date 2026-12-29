# arc42 10 — Qualitätsszenarien

Konkrete, messbare Prüfungen für die vier Qualitätsziele aus [01-ziele.md](01-ziele.md):

| ID | Qualitätsziel | Konkretes Szenario | Messbare Prüfung |
| --- | --- | --- | --- |
| `QS-01` | Austauschbare Datenbank | Wechsel von SQLite/lokalem Container auf Ziel-DB | Nur `IDbConnectionFactory`-Implementierung + Connection-String tauschen; `Domain` und `Web` bleiben unverändert (`0` geänderte Zeilen in `Domain`) |
| `QS-02` | Klare Modulgrenzen | Entwickler fügt versehentlich `Dapper` oder UI-Referenz in `Domain` ein | Build-/Architekturprüfung (`ref layers` / `ref check --forbid-package`) schlägt fehl |
| `QS-03` | Echte Verifikation ohne Echtdaten | Neue Migration + Repository-Query wird gepusht | `dotnet test --solution tabularasa.slnx --configuration Release` wendet Migrationen auf frische lokale DB an, prüft Hash-Tampering und besteht mit `0` Warnungen |
| `QS-04` | Lesbarer Fortschritt | Ein Vertical Slice wird abgeschlossen | `python scripts/release.py` aktualisiert `VERSION`, hält `CHANGELOG.md` bei <= 10 Einträgen (FIFO), setzt Tag `vX.Y.Z`, und Wiki wird per `forge.py write wiki` nachgezogen |
| `QS-05` | Saubere Legacy-Abgrenzung | Analyse eines nicht kompilierbaren Altprojekts | Altbestand bleibt unmodifiziert (`git status` sauber); Abhängigkeiten sind über `ref layers` / `ref assembly` und `.xaml` belegt |

## Morgen klären

- [ ] **Antwortzeiten & Datenmengen:** Wie viele gleichzeitige Benutzer und wie viele Datensätze pro Tabelle sind realistisch (1.000 vs. 10.000.000 Zeilen → Paging/Indizes von Tag 1)?
- [ ] **Verfügbarkeit / Wartungsfenster:** Ist kurzes Downtime-Fenster für Migrationen erlaubt oder muss Zero-Downtime (Expand/Contract) gelten?
- [ ] **Browser & Endgeräte:** Reicht aktueller Desktop-Edge/Chrome, oder werden Tablets/Touch/Offline-Fähigkeit gebraucht?
