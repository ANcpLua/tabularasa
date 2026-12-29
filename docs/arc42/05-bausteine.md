# arc42 05 — Bausteinsicht (C4 Ebene 2 & 3: Container & Komponenten)

> **C4-Regel (geprüft am 2026-12-29 mit Mermaid `11.17.2` aus Forgejo `17.0.5`, hell & dunkel):**
> C4 als `flowchart` statt `C4Container`/`C4Component`, Typ in Worten (`[Container: Technik]`,
> `[Komponente: Technik]`), Pfeile mit Aktion + Technik. Ebene 3 nur für den Container zeichnen, an
> dem gerade gebaut wird; Ebene 4 (Code) übernimmt der Quelltext selbst.

## Ebene 1 / C4 Container

```mermaid
%%{init: {"flowchart": {"subGraphTitleMargin": {"top": 6, "bottom": 26}}}}%%
flowchart TB
    sb(["<b>Sachbearbeitung</b><br/>[Person]"]):::person
    subgraph g["Arbeitsaufträge [System]"]
        web["<b>Web</b><br/>[Container: Blazor]<br/>Oberfläche im Browser"]:::container
        api["<b>API</b><br/>[Container: ASP.NET Core]<br/>Fachregeln und Endpunkte"]:::container
        db[("<b>Datenbank</b><br/>[Container: SQL Server]<br/>Aufträge und Verlauf")]:::container
    end
    alt["<b>Altsystem</b><br/>[Fremdes System]<br/>Bestandsdaten, nur lesend"]:::fremd
    sb -->|"bearbeitet Aufträge<br/>[HTTPS]"| web
    web -->|"ruft auf<br/>[JSON über HTTPS]"| api
    api -->|"liest und schreibt<br/>[SQL]"| db
    api -->|"übernimmt Stammdaten<br/>[SQL, nur lesen]"| alt
    classDef person fill:#08427b,stroke:#052e56,color:#ffffff
    classDef container fill:#2a6fb5,stroke:#1b4b7c,color:#ffffff
    classDef fremd fill:#5f6368,stroke:#3c4043,color:#ffffff,stroke-dasharray:5 3
```

## Ebene 2 / C4 Komponente (aktiver Container: API)

```mermaid
%%{init: {"flowchart": {"subGraphTitleMargin": {"top": 6, "bottom": 26}}}}%%
flowchart TB
    web["<b>Web</b><br/>[Container: Blazor]"]:::container
    subgraph g["API [Container: ASP.NET Core]"]
        ep["<b>AuftragEndpoints</b><br/>[Komponente: Minimal API]<br/>Nimmt Anfragen an, prüft Eingaben"]:::komponente
        reg["<b>AuftragRegeln</b><br/>[Komponente: reines C#]<br/>Entscheidet, was erlaubt ist, BR-001 bis BR-007"]:::komponente
        repo["<b>AuftragRepository</b><br/>[Komponente: Dapper]<br/>Raw SQL, parametrisiert"]:::komponente
    end
    db[("<b>Datenbank</b><br/>[Container: SQL Server]")]:::container
    web -->|"POST /auftraege<br/>[JSON]"| ep
    ep -->|"fragt, ob erlaubt"| reg
    ep -->|"speichert"| repo
    repo -->|"liest und schreibt<br/>[SQL]"| db
    classDef container fill:#2a6fb5,stroke:#1b4b7c,color:#ffffff
    classDef komponente fill:#85bbf0,stroke:#5d8fbf,color:#000000
```

## C#-Projekte & Abhängigkeitsgrenzen

| Baustein | Verantwortung | Abhängigkeiten |
| --- | --- | --- |
| `Tabularasa.Domain` | Fachliche Typen, Invarianten, Port-Interfaces | Keine (nur .NET BCL) |
| `Tabularasa.Data` | `IDbConnectionFactory`, `SqlMigrationRunner`, Dapper-Repositories | `Tabularasa.Domain`, `Dapper` |
| `Tabularasa.Contracts` | HTTP-/UI-DTOs (sobald API/Blazor dazu kommen) | Keine |
| `Tabularasa.Api` / `Web` | HTTP-Endpoints & Blazor-UI | `Domain`, `Data`, `Contracts` |
