# arc42 05 — Bausteinsicht (Level 1)

```mermaid
flowchart TD
    Web["Tabularasa.Web (Blazor)"] --> Contracts["Tabularasa.Contracts"]
    Api["Tabularasa.Api (ASP.NET Core)"] --> Contracts
    Api --> Domain["Tabularasa.Domain (reines Fachmodell)"]
    Api --> Data["Tabularasa.Data (Raw SQL + Dapper)"]
    Data --> Domain
    Data --> Sql["sql/migrations/*.sql"]
```

| Baustein | Verantwortung | Abhängigkeiten |
| --- | --- | --- |
| `Tabularasa.Domain` | Fachliche Typen, Invarianten, Port-Interfaces | Keine (nur .NET BCL) |
| `Tabularasa.Data` | `IDbConnectionFactory`, `SqlMigrationRunner`, Dapper-Repositories | `Tabularasa.Domain`, `Dapper` |
| `Tabularasa.Contracts` | HTTP-/UI-DTOs (sobald API/Blazor dazu kommen) | Keine |
| `Tabularasa.Api` / `Web` | HTTP-Endpoints & Blazor-UI | `Domain`, `Data`, `Contracts` |
