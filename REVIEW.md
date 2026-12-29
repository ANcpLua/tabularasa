# Review-Regeln (`REVIEW.md`)

Gelesen vom Zielzweig durch den strengen CI-Reviewer (`review.py` aus dem Forgejo-Plugin).
**Formregel:** Jeder **Stopp** verlangt eine wörtlich zitierte Zeile aus dem Diff und einen
konkreten Fall, in dem es schiefgeht. Alles, was sich nicht an einer Zeile belegen lässt, gehört
unter **Bemerkungen**.

## Stoppt (Blocker -> rot)

- **Geld & Mengen:** Beträge, Preise oder exakte Mengen in `double` oder `float` statt `decimal`;
  Runden ohne explizit festgelegte Rundungsregel (`MidpointRounding`).
- **SQL & Altbestand:** SQL aus zusammengesetztem Text statt Parametern; jeder Schreibzugriff
  auf ein Altsystem.
- **Migrationen:** Eine bereits bestehende Datei unter `sql/migrations/` nachträglich verändert
  statt eine neue Nummer anzulegen; eine Migration, die Daten/Tabellen/Spalten löscht, ohne dass
  die Beschreibung begründet warum.
- **Geschäftsregeln (`BR-xxx`):** Eine Geschäftsregel neu eingeführt oder geändert ohne Test,
  der ohne diese Änderung rot wäre.
- **Tests & Warnungen:** Ein Test gelöscht, übersprungen (`[Ignore]`) oder in seiner Erwartung
  ohne Begründung angepasst; eine Warnung per `#pragma`, `[SuppressMessage]` oder `NoWarn`
  unterdrückt.
- **Geheimnisse & Echtdaten:** Zugangsdaten, Tokens, Connection-Strings oder echte Kunden-/Firmendaten,
  auch in Testdaten (`sql/seed/`, `tests/`).
- **Architekturgrenzen:** `Tabularasa.Domain` bekommt eine Abhängigkeit auf SQL, UI oder ein
  fremdes Paket; Entity Framework (`Microsoft.EntityFrameworkCore.*`) kommt herein.

## Bemerkungen (nicht blockierend)

- Fachlogik direkt in `.razor`-Dateien statt in `Domain` oder schlanken Services.
- Unklare Namen, fehlendes `CancellationToken` auf I/O-Pfaden, doppelte Logik, fehlendes
  `@implements IDisposable` / `-=` bei Event-Subscriptions, oder Doku (`docs/arc42/`,
  `docs/ist-inventar/`), die nicht mehr zum Code passt.

## Nicht melden

- Stil, Einrückung und Formatierung — das prüft der Compiler (`TreatWarningsAsErrors=true`,
  `EnforceCodeStyleInBuild=true`).
