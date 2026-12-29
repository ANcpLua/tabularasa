# arc42 02 — Randbedingungen

| Bereich | Randbedingung |
| --- | --- |
| Sprache & Stack | Durchgängig C# / .NET (ASP.NET Core + Blazor) |
| Datenzugriff | **Kein Entity Framework** — parametrisiertes Raw SQL + Dapper + nummerierte `.sql`-Migrationen |
| Datenbank | Leeres Ziel-Schema; lokale Entwicklung über Podman-/Docker-Container (`docker/compose.*.yml`) |
| Git & Hosting | Privates **Forgejo** (`git` + `forge.py` / `tea`) |
| Datenschutz | Keine echten Firmen-/Kundendaten im Repo oder in lokalen Testdaten (`sql/seed/`) |
