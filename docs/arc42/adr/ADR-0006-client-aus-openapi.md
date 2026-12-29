# ADR-0006: Der Client kommt aus der OpenAPI-Datei, erzeugt von Kiota

- **Status:** Vorschlag
- **Datum:** 2026-12-30

## Worum es geht

Oberflächen und andere Programme rufen die API auf. Wer schreibt den Code dafür, und woran merkt man, dass er nicht mehr passt?

## Entscheidung

1. Der Build der API schreibt `openapi/tabularasa.json`. Die Datei ist eingecheckt, jede Änderung an der API steht damit im Diff.
2. [Kiota](https://learn.microsoft.com/en-us/openapi/kiota/overview) (Microsoft, MIT) erzeugt daraus den C#-Client in `src/Tabularasa.Client/Generated`. Auch er ist
   eingecheckt, zum Bauen braucht man Kiota also nicht.

„Swagger“ und Kiota sind keine Gegensätze: Swagger ist der alte Name für OpenAPI, also für die Beschreibung. Kiota liest sie. Die Seite zum
Durchklicken (Swagger UI) ist ein drittes Ding und hier nicht dabei; ASP.NET Core legt sie seit .NET 9 nicht mehr an.

## Was dabei herauskam

- ASP.NET Core 10 beschreibt Zahlen in der Standardeinstellung als „Zahl oder Text“. `Program.cs` stellt `NumberHandling` auf `Strict`, in den Einstellungen der
  Controller und in denen, die OpenAPI liest. Damit steht im Client `int` (nachgesehen am 2026-12-30 mit Kiota 1.40.0).
- Kiota macht jedes Feld nullable, auch Pflichtfelder. Wer den Client benutzt, prüft an einer Stelle.

## Verworfen

- **Nur ein gemeinsames Contracts-Projekt:** reicht für Blazor allein, hilft aber keinem Programm in einer anderen Sprache.
- **Von Hand geschriebener HttpClient-Code:** Niemand merkt, wenn er nicht mehr passt.
