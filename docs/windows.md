# Windows 11: Vom leeren Laptop bis zum ersten grünen Test

Ziel: Alle Tests laufen lokal grün, die API startet lokal über SQLite (**kein Docker oder Podman nötig**).
Welche Zieldatenbank später eingesetzt wird, bleibt offen; der lokale Start hängt nicht davon ab.

## 1. Repository klonen und Vorlage sperren

```powershell
git clone <URL-eures-privaten-Forgejo-Repos>
cd tabularasa
git config --global core.longpaths true
```

Wurde direkt von der öffentlichen Vorlage geklont, `origin` sofort umhängen (`bootstrap.ps1` sperrt eine
öffentliche Vorlage ebenfalls automatisch, bevor etwas installiert wird):

```powershell
git remote rename origin vorlage
git remote set-url --push vorlage GESPERRT-oeffentliches-GitHub
git remote add origin <URL-eures-privaten-Forgejo-Repos>
git remote -v
```

## 2. Werkzeuge einrichten (mit oder ohne Adminrechte)

Standardweg in Windows PowerShell 5.1 (oder `pwsh` 7):

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\bootstrap.ps1
```

Was `bootstrap.ps1` tut:
- Prüft `dotnet --list-sdks` auf **.NET 10 SDK oder neuer** (überspringt nicht mehr fälschlich, wenn bereits
  ein älteres `.NET 8` auf dem Laptop liegt).
- Verlangt standardmäßig weder Docker noch Podman (`-ContainerRuntime podman|docker` nur bei Bedarf).
- Pinnt bei `winget` immer `--source winget` (umgeht `msstore`-Zertifikatsfehler `0x8a15005e` hinter Firmen-Proxys, ohne Zertifikatsprüfungen abzuschalten) und wertet „bereits installiert / kein anwendbares Upgrade“ (`0x8A15002B`, `0x8A150061`) als Erfolg.
- **Bricht nicht ab**, wenn `winget` fehlt, per Richtlinie gesperrt ist oder Adminrechte fehlen: Es prüft alle
  Werkzeuge zu Ende und nennt für jedes fehlende Werkzeug den Weg ohne Adminrechte.

### Weg ohne Adminrechte

| Werkzeug | Installation im Benutzerprofil (ohne Adminrechte) |
| --- | --- |
| **.NET 10 SDK** | `Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile "$env:TEMP\dotnet-install.ps1"`<br>`& "$env:TEMP\dotnet-install.ps1" -Channel 10.0 -InstallDir "$env:LOCALAPPDATA\Microsoft\dotnet"` |
| **Git** | PortableGit (64-Bit) von `git-scm.com/downloads/win` nach `%LOCALAPPDATA%\Programs\Git` entpacken und `%LOCALAPPDATA%\Programs\Git\cmd` in den Benutzer-`PATH` aufnehmen. |
| **Python 3** | Im Terminal `python` aufrufen (öffnet den Microsoft Store; installiert Python 3 ohne Adminrechte) oder Per-User-Installer von `python.org/downloads/windows/`. |
| **PowerShell 7** *(empfohlen)* | `winget install --id Microsoft.PowerShell --exact --source winget --scope user` oder portables `win-x64`-ZIP von GitHub Releases nach `%LOCALAPPDATA%\Programs\PowerShell`. Alle Skripte laufen auch in Windows PowerShell 5.1. |

**Wichtig bei vorhandenem .NET 8:** Unter Windows steht der System-`PATH` (`C:\Program Files\dotnet`) immer vor
dem Benutzer-`PATH`. Liegt dort bereits `.NET 8`, findet `dotnet` das neue `.NET 10` im Benutzerordner erst,
wenn dieser Ordner **vor** dem System-`PATH` steht (z. B. im PowerShell-Profil `$PROFILE`):

```powershell
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
dotnet --list-sdks
```

## 3. Arbeiten ohne Internet / ohne `nuget.org`

1. **Einmalig auf einem Rechner mit NuGet-Zugang** alle Pakete sammeln (direkte + transitive Pakete für
   `net8.0` und `net10.0`, `MSTest.Sdk` aus `global.json` und lokale Tools wie `kiota` aus
   `.config/dotnet-tools.json`):
   ```powershell
   .\scripts\pakete.ps1 C:\pakete
   # Beim Sammeln unter macOS/Linux für einen Windows-Laptop zusätzlich:
   # pwsh -File ./scripts/pakete.ps1 ./pakete -Runtime win-x64
   ```
2. **Den Ordner `pakete` auf den Offline-Laptop kopieren** und dort als einzige Quelle aktivieren:
   ```powershell
   .\scripts\pakete.ps1 -Use C:\pakete
   ```
   Das Skript schreibt eine lokale `nuget.config` mit `<clear />` auf `packageSources`, `packageSourceMapping`
   und `disabledPackageSources`. Diese maschinenspezifische `nuget.config` nicht einchecken; zum Zurückwechseln
   auf Standard-Quellen einfach löschen.
3. **Offline wiederherstellen:** `dotnet restore tabularasa.slnx` und `dotnet tool restore`.

## 4. Erster grüner Test und API starten

```powershell
dotnet test --solution tabularasa.slnx
python -m unittest discover -s tests
dotnet run --project src/Tabularasa.Api
```

In der Umgebung `Development` legt `Tabularasa.Api` automatisch `tabularasa.local.db` (SQLite) an, führt alle
Migrationen und Beispieldaten aus und meldet lokal als `developer` an.

## 5. CI auf Forgejo 17 (Windows-Runner)

`.forgejo/workflows/ci.yml` zielt auf das Label `windows` (in `%LOCALAPPDATA%\forgejo-runner\config.yaml` als
`labels: ["windows:host"]`, `cache.enabled: false`). Der Workflow:
- braucht **keine Internet-Aktionen** (reines `git`-Checkout über `forgejo.token` (im Skript `CI_TOKEN`), kein `actions/checkout`, kein Node.js),
- funktioniert mit `pwsh` 7 wie auch Windows PowerShell 5.1 (bei 5.1 `PSExecutionPolicyPreference: RemoteSigned` in `runner.envs` setzen),
- prüft Restore, Release-Build, unveränderte `openapi/tabularasa.json`, `.NET`-Tests (MSTest/MTP), Python-Tests und `python -m tools.blackbox`.

Läuft der Runner ohne `nuget.org`, die lokale Paketquelle in `%APPDATA%\NuGet\NuGet.Config` des Runner-Kontos
hinterlegen (nicht im Checkout-Ordner, da `git clean -ffdx` diesen bereinigt).

Ohne Runner mit dem Label `windows` bleibt der Lauf auf „wartend“ stehen. Das ist kein Fehler im Code.

## Prüfstand

Auf macOS mit `pwsh` 7.7 und `.NET SDK 11.0.101` geprüft: `pakete.ps1` (Sammeln, `-Use`, Offline-Restore,
`kiota`, Release-Build, 24 .NET-Tests mit leerem `NUGET_PACKAGES` und `DOTNET_CLI_HOME`), `bootstrap.ps1`-Logik
und PowerShell-5.1-Syntaxregeln (`tests/test_bootstrap.py`) sowie das `git`-Checkout-Verfahren aus `ci.yml`.
Auf Windows Server 2025 prüft `.github/workflows/windows-e2e.yml` bei jedem Push auf `main`, bei Pull Requests und auf
Abruf: `bootstrap.ps1` unter Windows PowerShell 5.1 (unter `pwsh` 7 nur mit `-DryRun`), Release-Build, unveränderte
`openapi/tabularasa.json`, .NET-Tests, Python-Tests (darin `dotnet new bereich`), `tools.blackbox` und `inventar.py`.
Auf einem echten Windows-11-Firmenlaptop geprüft (2026-12-30): `winget` ohne `--source winget` scheitert an
`msstore` (`0x8a15005e`); mit `--source winget` funktioniert `Git.Git` (meldet bei aktuellem Stand „already
installed / no applicable upgrade“).
**Noch nicht geprüft** (erst am Windows-11-Laptop verifizieren): Windows-Store-Python,
`dotnet-install.ps1`, `bootstrap.ps1` ohne Adminrechte als Ganzes, die Windows-Anmeldung und ein echter Lauf
auf `forgejo-runner` unter Windows.
