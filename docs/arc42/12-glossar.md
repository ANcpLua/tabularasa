# arc42 12 — Glossar

## Fachliche Begriffe

Die einzige Quelle für fachliche Begriffe und Namens-Fallen aus dem Altbestand ist
[docs/ist-inventar/02-glossar.md](../ist-inventar/02-glossar.md). Fachbegriffe werden dort gepflegt
und hier nicht dupliziert, damit nichts auseinanderläuft.

## Architektur- & Prozessbegriffe

| Begriff | Bedeutung in diesem Projekt |
| --- | --- |
| **Clean-Room-Neubau** | Neubau aus eigenem Code auf leerer Ziel-DB; Altbestand wird ausschließlich read-only zur fachlichen Analyse gelesen |
| **Ist-Inventar** | Die fünf belegten Bestandsdateien unter `docs/ist-inventar/` (`01`–`05`) mit `file:line`-Nachweisen und Entscheidungsspalte |
| **Vertical Slice** | Vollständiger fachlicher Durchstich (Domain + SQL-Migration + Dapper-Repository + API/Blazor-UI + Tests) für eine User Story |
| **FIFO-10-Changelog** | `CHANGELOG.md` hält maximal die 10 neuesten Releases; ältere Einträge rutschen heraus und bleiben als Git-Tags erhalten |
| **ADR** | Architecture Decision Record unter `docs/arc42/adr/` — dokumentiert eine nicht-triviale Entscheidung samt Alternativen und Folgen |
| **`IDbConnectionFactory`** | Schlanke Port-Schnittstelle zum Öffnen einer Datenbankverbindung, damit Test-DB und Ziel-DB austauschbar bleiben |
