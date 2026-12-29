# arc42 06 — Laufzeitsicht

Zwei Kernabläufe decken 90 % des Alltags im Neubau ab; weitere fachliche Flows ergänzen wir pro
User Story direkt hier.

## 1. Start & Schema-Migration (idempotent)

```mermaid
sequenceDiagram
    participant App as ASP.NET Core / Worker
    participant Runner as SqlMigrationRunner
    participant Db as Ziel-DB

    App->>Runner: ApplyAsync(sql/migrations)
    Runner->>Db: Ensure schema_migrations table
    loop Jede nummerierte .sql-Datei
        Runner->>Db: SHA-256 gegen schema_migrations prüfen
        alt Unbekannt
            Runner->>Db: BEGIN -> SQL ausführen -> Hash speichern -> COMMIT
        else Hash identisch
            Runner-->>App: Überspringen (idempotent)
        else Hash abweichend
            Runner-->>App: InvalidOperationException (Start abbrechen)
        end
    end
```

## 2. Typischer Fach-Durchstich (Vertical Slice)

```mermaid
sequenceDiagram
    participant Browser as Benutzer (Browser)
    participant Web as Blazor UI
    participant Api as ASP.NET Core API
    participant Domain as Tabularasa.Domain
    participant Data as Dapper Repository
    participant Db as Ziel-DB

    Browser->>Web: Aktion auslösen
    Web->>Api: HTTP-Aufruf (Shared Contract DTO)
    Api->>Domain: Fachregel & Invarianten prüfen
    Api->>Data: Port-Aufruf (I*Repository)
    Data->>Db: Parametrisiertes Raw SQL (IDbConnectionFactory)
    Db-->>Data: Zeilen / Fehler
    Data-->>Api: Domain-Ergebnis
    Api-->>Web: HTTP Status + Contract DTO
    Web-->>Browser: Zustand aktualisieren
```

## Morgen klären

- [ ] **Blazor-Hosting-Modus:** Interactive Server (einfach, direkt im internen Netz, kein separates API-Hop nötig) oder WebAssembly / Interactive Auto über HTTP-API?
- [ ] **Hintergrundjobs / lange Läufe:** Gibt es Import-, Export- oder ERP-Synchronisationsläufe, die länger als ein HTTP-Request dauern (z. B. `BackgroundService` + Job-Tabelle)?
- [ ] **Transaktionsgrenzen:** Welche Fachvorgänge schreiben in mehr als eine Tabelle und brauchen explizite `IDbTransaction` über mehrere Repository-Aufrufe?
