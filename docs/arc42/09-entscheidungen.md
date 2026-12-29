# arc42 09 — Architekturentscheidungen (ADRs)

Wichtige, schwer rückgängig zu machende Entscheidungen liegen nummeriert unter [adr/](adr/)
(Vorlage: [ADR-0000-template.md](adr/ADR-0000-template.md)).

## Geplante erste ADRs nach dem Ist-Inventar

| ADR | Thema | Status |
| --- | --- | --- |
| `ADR-0001` | Datenzugriff: Raw SQL + Dapper + nummerierte `.sql`-Migrationen (kein EF Core) | Vorbereitet |
| `ADR-0002` | Blazor-Hosting-Modus & API-Grenze (Server vs. WASM/Auto, Shared Contracts vs. Kiota) | Offen (morgen klären) |
| `ADR-0003` | Authentifizierung & Autorisierung | Offen (morgen klären) |
| `ADR-0004` | Ablösestrategie für bestehende Desktop-/WPF-Funktionen | Offen (nach Ist-Inventar) |
| [`ADR-0005`](adr/ADR-0005-dotnet-10.md) | .NET 10 statt .NET 8 (Support von .NET 8 endete am 10. November 2026) | Vorschlag |
| [`ADR-0006`](adr/ADR-0006-client-aus-openapi.md) | C#-Client aus der OpenAPI-Datei, erzeugt von Kiota | Vorschlag |
