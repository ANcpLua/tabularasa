# ADR-0005: Ein Neubau beginnt auf .NET 10, nicht auf .NET 8

- **Status:** Vorschlag
- **Datum:** 2026-12-30

## Worum es geht

Wer von .NET 8 kommt, könnte dort weitermachen, weil alle es kennen. Oder gleich auf einer neueren Version anfangen.

## Was feststeht

| Version | Art | Support bis | Letzter Stand |
| --- | --- | --- | --- |
| .NET 8 | LTS | **10. November 2026, vorbei** | 8.0.34 (10. November 2026) |
| .NET 9 | STS | **10. November 2026, vorbei** | 9.0.23 (10. November 2026) |
| **.NET 10** | **LTS** | **14. November 2028** | 10.0.16 (8. Dezember 2026) |
| .NET 11 | STS | 14. November 2028 | 11.0.1 (8. Dezember 2026) |

Quelle: [Support-Richtlinie von Microsoft](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) und die
[maschinenlesbare Release-Liste](https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json), gelesen am 2026-12-30.

- Microsoft schreibt über das Ende des Supports: „no longer provides fixes, updates, or online technical assistance“, und
  „You are strongly recommended to not use out-of-support software.“
- Am 8. Dezember 2026 hat .NET 10.0.16 [23 Sicherheitslücken](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.16/10.0.16.md)
  geschlossen. Eine davon ließ Blazor Server Daten zwischen zwei Benutzern durchsickern (CVE-2026-133297).
- Für .NET 8 gab es im Dezember kein Update mehr. **Ob .NET 8 von diesen Lücken betroffen ist, steht in Microsofts Meldungen nicht:** Sie nennen
  nur die Versionen, die noch gepflegt werden. Man weiß es also nicht, und Microsoft prüft es nicht mehr.

## Entscheidung

Der Neubau beginnt auf .NET 10. Der alte Bestand wird dafür nicht angefasst.

## Warum nicht .NET 11

Beide enden am selben Tag. .NET 10 ist seit einem Jahr im Einsatz und die LTS-Version, .NET 11 erst seit November 2026. Der Wechsel
später ist eine Zeile in `Directory.Build.props`.

## Folgen

- `Tabularasa.Kit` und `Tabularasa.Client` werden auch für `net8.0` gebaut. Der alte Bestand kann die neue API also aufrufen, ohne selbst umzuziehen.
- Auf den Rechnern und dem Server muss .NET 10 liegen. Es liegt neben .NET 8. Auf einem IIS-Server gehört die Installation in ein
  Wartungsfenster, weil danach ein Neustart von IIS nötig sein kann, oder man liefert die Laufzeit mit der Anwendung aus (self-contained).
- Zieht später auch alter Code um, sind diese Änderungen zwischen 8 und 10 am ehesten zu spüren (Listen für
  [9](https://learn.microsoft.com/en-us/dotnet/core/compatibility/9.0) und [10](https://learn.microsoft.com/en-us/dotnet/core/compatibility/10.0)):
  `BinaryFormatter` wirft immer; `HttpClientFactory` nimmt `SocketsHttpHandler`; in WPF sind leere `RowDefinitions` und `ColumnDefinitions` ein Fehler, und ein falsch benutztes `DynamicResource` beendet die Anwendung.

## Offen

- [ ] Hält ein Paket oder ein Server den alten Bestand auf seiner Version fest?
- [ ] Wer installiert .NET 10 auf dem Zielserver?
