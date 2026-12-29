# arc42 04 — Lösungsstrategie

1. **Vertical Slices statt Schichten-Friedhof:** Jede User Story liefert Domain-Regeln + SQL-Migration +
   Raw-SQL-Repository + Endpoint/Blazor-UI + Tests in einem geschlossenen Durchstich.
2. **Explizites SQL statt ORM-Magie:** Jede Abfrage ist direkt lesbar, parametrisiert und gegen eine echte
   SQL-Engine getestet.
3. **Idempotente Migrationen mit Hash-Prüfung:** `SqlMigrationRunner` führt `sql/migrations/*.sql` genau
   einmal in lexikografischer Reihenfolge aus und bricht laut ab, wenn eine bereits angewandte Datei
   nachträglich verändert wurde.
4. **Shared Contracts für Blazor, Kiota bei Bedarf:** Interne Blazor-Clients teilen schlanke C#-`record`-Contracts;
   für externe Clients generiert Microsoft Kiota aus `Microsoft.AspNetCore.OpenApi`.
