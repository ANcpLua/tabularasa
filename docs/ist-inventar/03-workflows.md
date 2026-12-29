# 03 — Geschäftsvorfälle & Workflows (Ist-Inventar)

| ID | Geschäftsvorfall | Trigger | Ablauf (Kurz) | Fehlerfälle | Fundstelle | Entscheidung |
| --- | --- | --- | --- | --- | --- | --- |
| WF-001 | `<Name>` | `<Trigger>` | `<Schritt 1 -> 2 -> Ergebnis>` | `<Fehler>` | `<datei.cs:Zeile>` | `[ ] Übernehmen \| [ ] Neu denken \| [ ] Weglassen` |

## Hauptablauf (Mermaid)

```mermaid
sequenceDiagram
    actor User
    participant App as Anwendung
    participant DB as Datenbank
    User->>App: Aktion auslösen
    App->>DB: Daten laden / speichern
    App-->>User: Ergebnis
```
