# arc42 07 — Verteilungssicht

## Entwicklung (Workstation, ohne Echtdaten)

```mermaid
flowchart LR
    Dev["Entwickler-Laptop (Windows 11)"] --> Blazor["Tabularasa.Web / Api (Kestrel, localhost)"]
    Blazor --> LocalDb[("Lokale Test-DB (Podman/Docker oder SQLite)")]
    Dev --> Git["git / forge.py"] --> Forgejo["Privates Forgejo"]
    Forgejo -.-> Runner["Windows Host Runner (windows:host)"]
```

## Zielbetrieb (Platzhalter — nach Klärung festziehen)

| Knoten | Komponente | Laufzeit / Technik | Status |
| --- | --- | --- | --- |
| App-Server | `Tabularasa.Web` + `Tabularasa.Api` | Windows Server (IIS/Kestrel) oder Linux-Container? | Offen |
| Datenbank-Server | Ziel-Datenbank | Echte SQL-Engine (MSSQL / PostgreSQL / SAP ASE?) | Offen |
| CI / Git | Privates Forgejo + Windows-Host-Runner | Forgejo 17 + `forgejo-runner` (`windows:host`) | Geplant |

## Morgen klären

- [ ] **Ziel-Betriebssystem & Hosting:** Läuft die Produktiv-App auf Windows Server (IIS / Windows Service) oder als Container (Linux/Podman/Docker)?
- [ ] **Datenbank-Engine & Treiber:** Welche exakte DB-Engine + Version steht im Zielbetrieb (MS SQL Server, PostgreSQL, SAP ASE, Oracle) und welche Netzwerk-Freigaben gelten?
- [ ] **Deployment & Migrationen:** Werden `sql/migrations/*.sql` automatisch beim App-Start angewandt oder als eigener Release-Schritt vor dem Start ausgeführt?
- [ ] **Konfiguration & Secrets:** Wo liegen Produktiv-Connection-Strings (Umgebungsvariablen, Windows-Secret-Store, geschützte `appsettings.Production.json` außerhalb von Git)?
