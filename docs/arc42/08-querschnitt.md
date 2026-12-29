# arc42 08 — Querschnittliche Konzepte

Verbindliche Standardregeln für alle Slices, damit kein zweiter „Mud“ entsteht:

| Querschnitt | Standard im Neubau | Begründung / Umsetzung |
| --- | --- | --- |
| **Modulgrenzen** | `Domain` hat null Paket-Abhängigkeiten auf SQL, HTTP oder UI | Überprüfbar via `ref layers` (`Domain` darf nicht auf `Data`/`Web` zeigen) |
| **Datenzugriff** | Parametrisiertes Raw SQL + Dapper hinter `IDbConnectionFactory` | Kein Entity Framework, keine String-Konkatenation in SQL, explizite Transaktionen |
| **Fehlerbehandlung** | Fachfehler als explizite Rückgabetypen (Result / Discriminated Union), Exceptions nur für echte Störungen | Keine stillen `catch (Exception) {}`, eindeutige HTTP `ProblemDetails` an der API-Grenze |
| **Validierung** | Eingabeprüfung an der Grenze (Contract/Endpoint) + Invarianten in `Domain` | Ungültige Zustände sind im Fachmodell nicht darstellbar |
| **Logging & Telemetrie** | Strukturiertes `ILogger<T>` (Source-Generated `[LoggerMessage]`) + OpenTelemetry-fähig | Keine Secrets, Passwörter, Tokens oder personenbezogene Kundendaten in Logs |
| **UI (Blazor)** | 100 % reines C#/Blazor ohne kostenpflichtige UI-Suites; Komponenten mit Events setzen `@implements IDisposable` | Kein Lizenz-Lock-in, keine Memory-Leaks durch offene Event-Subscriptions |
| **Tests** | `MSTest.Sdk` / Microsoft.Testing.Platform; Unit-Tests für `Domain`, echte SQL-Tests für `Data` | Keine Mocks für SQL-Abfragen; jeder neue Slice bringt mindestens einen positiven und einen Fehler-Test |
| **Konfiguration & Secrets** | Connection-Strings nie im Repo; lokal über `docker/.env` (`.gitignore`) / User Secrets | Saubere Trennung zwischen Code, Test-DB und Ziel-DB |
| **Build-Qualität** | `Nullable=enable`, `TreatWarningsAsErrors=true`, keine unbegründeten `#pragma`-Suppressions | Probleme sofort sichtbar statt aufgeschoben |

## Morgen klären

- [ ] **Authentifizierung & Rechte:** Windows Authentication (Kerberos/NTLM), OpenID Connect / Entra ID oder lokale Benutzerverwaltung mit Rollen?
- [ ] **Audit-Log / Nachvollziehbarkeit:** Müssen fachliche Änderungen protokolliert werden (`CreatedBy`, `UpdatedAt`, eigene Audit-Tabelle)?
- [ ] **Sprache & Zeitzonen:** Immer `UTC` in der Datenbank (`DateTimeOffset`) und lokale Darstellung nur in der UI?
- [ ] **UI-Basis:** Reines HTML/CSS + eigene schlanke Blazor-Komponenten oder eine kostenlose Open-Source-Komponentenbibliothek?
