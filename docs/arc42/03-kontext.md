# arc42 03 — Kontextabgrenzung (Zielbild)

Bereinigtes Ziel-Kontextdiagramm auf Basis von [docs/ist-inventar/01-kontext.md](../ist-inventar/01-kontext.md):

```mermaid
flowchart LR
    User["Benutzer (Browser)"] --> Web["Blazor Frontend"]
    Web --> Api["ASP.NET Core API"]
    Api --> Db[("Ziel-DB (lokal Docker, später austauschbar)")]
    Api -.-> Ext["Externe Schnittstellen (falls benötigt)"]
```
