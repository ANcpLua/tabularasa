# arc42 01 — Einführung & Qualitätsziele

## Fachliches Ziel

Clean-Room-Neubau auf leerer Ziel-Datenbank auf Basis des abgehakten [Ist-Inventars](../ist-inventar/04-geschaeftsregeln.md)
und der User Stories.

## Top-Qualitätsziele (Priorität 1–4)

1. **Austauschbare Datenbank:** Laufzeit und Tests hängen an einer dünnen `IDbConnectionFactory` + Raw SQL;
   Wechsel von lokaler Docker-Test-DB auf Ziel-DB erfordert nur Konfiguration.
2. **Klare Modulgrenzen:** `Domain` hat null Abhängigkeiten auf SQL, UI oder Dritt-SDKs.
3. **Echte Verifikation ohne Echtdaten:** Alle SQL-Abfragen und Migrationen werden gegen eine echte lokale
   SQL-Engine mit rein synthetischen Testdaten getestet.
4. **Lesbarer Fortschritt für Stakeholder:** Selbstregulierende SemVer-Releases + gekappter FIFO-10-`CHANGELOG.md`.
