# arc42 — Schlanke Zielarchitektur

Zwölf kurze Kapitel für den Clean-Room-Neubau — kein Dokumentations-Friedhof, sondern lebende
Arbeitsseiten mit konkreten Klärungsfragen. Die C4-Ebenen landen direkt in den passenden Kapiteln
(Kontext in `03`, Container & Komponenten in `05`, Verteilung in `07`).

**C4-Regel (geprüft am 2026-12-29 mit Mermaid `11.17.2` aus Forgejo `17.0.5`, hell & dunkel):**
C4 immer als `flowchart` mit Typ in Worten (`[Person]`, `[System]`, `[Container: Technik]`,
`[Komponente: Technik]`, `[Fremdes System]`) zeichnen — nicht als `C4Context` oder `C4Container`,
weil Mermaids C4-Syntax Beschriftungen über Kästen legt und im dunklen Thema kaum lesbar ist.
Ebene 3 nur für den aktuell bearbeiteten Container, Ebene 4 übernimmt der Code.

| Nr. | Kapitel | Zweck |
| --- | --- | --- |
| 01 | [Einführung & Qualitätsziele](01-ziele.md) | Fachliches Ziel und Top-4-Qualitätsziele |
| 02 | [Randbedingungen](02-randbedingungen.md) | Fester Stack (C#, Blazor, Raw SQL/Dapper, kein EF, Forgejo) |
| 03 | [Kontextabgrenzung](03-kontext.md) | C4 Level 1 (Systemkontext) — bereinigtes Zielbild |
| 04 | [Lösungsstrategie](04-loesungsstrategie.md) | Vertical Slices, explizites SQL, Migrationen, Contracts |
| 05 | [Bausteinsicht](05-bausteine.md) | C4 Level 2/3 (Container & Komponenten) + Modulgrenzen |
| 06 | [Laufzeitsicht](06-laufzeit.md) | Zentrale Abläufe (Startup/Migrationen, Fach-Slice, Fehlerpfad) |
| 07 | [Verteilungssicht](07-verteilung.md) | Lokal (Podman/Docker + Host-Runner) vs. Zielbetrieb |
| 08 | [Querschnittliche Konzepte](08-querschnitt.md) | Auth, Fehlerbehandlung, Logging, SQL, Tests, UI-Regeln |
| 09 | [Architekturentscheidungen](09-entscheidungen.md) | Index auf `adr/` ([Template](adr/ADR-0000-template.md)) |
| 10 | [Qualitätsszenarien](10-qualitaet.md) | Messbare Prüfungen für die 4 Qualitätsziele |
| 11 | [Risiken & technische Schulden](11-risiken.md) | Offene Risiken beim Neubau neben Altbestand + Gegenmaßnahmen |
| 12 | [Glossar](12-glossar.md) | Verweis auf das [Ist-Inventar](../ist-inventar/02-glossar.md) + Architekturbegriffe |
