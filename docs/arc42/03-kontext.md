# arc42 03 — Kontextabgrenzung (C4 Ebene 1: Systemkontext)

Bereinigtes Ziel-Kontextdiagramm auf Basis von [docs/ist-inventar/01-kontext.md](../ist-inventar/01-kontext.md).

> **C4-Regel (geprüft am 2026-12-29 mit Mermaid `11.17.2` aus Forgejo `17.0.5`, hell & dunkel):**
> C4 als `flowchart` zeichnen, nicht als `C4Context` oder `C4Container` (Mermaids C4-Syntax zeichnet
> zu klein, überlagert Beschriftungen und ist im dunklen Thema kaum lesbar). Jeder Kasten benennt
> seinen Typ in Worten (`[Person]`, `[System]`, `[Fremdes System]`) und jeder Pfeil Aktion + Protokoll.

```mermaid
flowchart TB
    sb(["<b>Sachbearbeitung</b><br/>[Person]<br/>Legt Aufträge an und schließt sie ab"]):::person
    tl(["<b>Teamleitung</b><br/>[Person]<br/>Sieht, was offen ist"]):::person
    sys["<b>Arbeitsaufträge</b><br/>[System]<br/>Verwaltet Aufträge von der Annahme bis zum Abschluss"]:::system
    alt["<b>Altsystem</b><br/>[Fremdes System]<br/>Liefert Bestandsdaten, nur lesend"]:::fremd
    mail["<b>E-Mail-Server</b><br/>[Fremdes System]<br/>Verschickt Benachrichtigungen"]:::fremd
    sb -->|"bearbeitet Aufträge<br/>[HTTPS]"| sys
    tl -->|"liest Auswertungen<br/>[HTTPS]"| sys
    sys -->|"übernimmt Stammdaten<br/>[SQL, nur lesen]"| alt
    sys -->|"schickt Nachrichten<br/>[SMTP]"| mail
    classDef person fill:#08427b,stroke:#052e56,color:#ffffff
    classDef system fill:#1168bd,stroke:#0b4884,color:#ffffff
    classDef fremd fill:#5f6368,stroke:#3c4043,color:#ffffff,stroke-dasharray:5 3
```

## Morgen klären

- [ ] Welche echten Benutzerrollen (`[Person]`) und Nachbarsysteme (`[Fremdes System]`) ersetzen die Beispielknoten oben?
- [ ] Welche Fremdsysteme werden nur lesend angebunden und welche bekommen Schreibzugriffe?
