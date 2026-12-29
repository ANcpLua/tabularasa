# 01 — Kontext & Nachbarsysteme (Ist-Inventar)

> Quelle: Read-Only-Code-Analyse (Alt-Kommentare ignoriert). Jede Zeile braucht eine Fundstelle `Datei:Zeile`.

## Akteure / Rollen

| Rolle | Was sie tut | Fundstelle |
| --- | --- | --- |
| `<Rolle>` | `<Aktion>` | `<datei.cs:Zeile>` |

## Externe Systeme & Schnittstellen

| System | Richtung | Protokoll / Format | Auth | Fundstelle |
| --- | --- | --- | --- | --- |
| `<System>` | ein / aus / bidi | HTTP / SQL / Datei / Mail | `<Auth>` | `<datei.cs:Zeile>` |

## Kontextdiagramm (Ist)

```mermaid
flowchart LR
    User["Benutzer / Rolle"] --> Sys["Altbestand (Ist)"]
    Sys --> Db[("Datenbank (Engine klären)")]
    Sys --> Ext["Nachbarsystem"]
```
