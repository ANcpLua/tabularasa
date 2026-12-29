# Tabularasa.Web

Eine Seite für WorkItems (Blazor, Interactive Server). Sie kennt nur den Client aus `src/Tabularasa.Client` und weder Datenbank noch Domain.

```powershell
dotnet run --project src/Tabularasa.Api     # zuerst die API
dotnet run --project src/Tabularasa.Web
```

Die Adresse der API steht in `appsettings.Development.json` unter `Api:BaseUrl`.

| Ich will ... | Datei |
| --- | --- |
| ändern, was die Seite tut | `WorkItemsPageModel.cs` (ohne Browser testbar) |
| ändern, wie sie aussieht | `Components/Pages/WorkItems.razor`, `wwwroot/app.css` |

## Offen, bevor echte Leute sie benutzen

Außerhalb von Development verlangt die Seite eine Windows-Anmeldung. Die API dahinter sieht aber **das Konto, unter dem diese Anwendung
läuft**, und nicht die Person am Bildschirm: Rechte und Protokoll in der API gelten dann für dieses Konto. Soll die API die Person
kennen, braucht es Kerberos-Delegierung oder eine Anmeldung mit Token (OpenID Connect). Das entscheidet, wer das Netz betreibt; bis dahin
gehört nichts Persönliches auf diese Seite.
