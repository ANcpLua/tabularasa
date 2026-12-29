# 00 — Technisches Ist-Inventar (`tests/fixtures/altbestand`)

Rein lesender Befund ohne Build, ohne Restore und ohne Netzwerkzugriff.
Support-Ende laut `https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json` (gelesen am 2026-12-30).

- **Projekte:** 7 · **Geprüfte Code-Dateien:** 9 · **Tests:** 4

## 1. Projekte

| Projekt | Art | Zielframework | Ende des Supports | Verweise |
| --- | --- | --- | --- | --- |
| `mobile/LagerAlt.Scanner/build.gradle.kts` | Kotlin | `JVM 21 (Kotlin)` | nicht .NET (JVM/Kotlin) | — |
| `src/LagerAlt.Api/LagerAlt.Api.csproj` | API | `net10.0` | 2028-11-14, aktiv (LTS) | `src/LagerAlt.Daten/LagerAlt.Daten.csproj` |
| `src/LagerAlt.Daten/LagerAlt.Daten.csproj` | Bibliothek | `net8.0` | 2026-11-10, beendet (LTS) | `src/LagerAlt.Kern/LagerAlt.Kern.csproj` |
| `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj` | WPF | `net48` | .NET Framework (Windows-Lebenszyklus) | `src/LagerAlt.Daten/LagerAlt.Daten.csproj` |
| `src/LagerAlt.Kern/LagerAlt.Kern.csproj` | Bibliothek | `net8.0` | 2026-11-10, beendet (LTS) | `src/LagerAlt.Daten/LagerAlt.Daten.csproj` |
| `src/LagerAlt.Web/LagerAlt.Web.csproj` | Blazor | `net8.0` | 2026-11-10, beendet (LTS) | `src/LagerAlt.Daten/LagerAlt.Daten.csproj` |
| `tests/LagerAlt.Tests/LagerAlt.Tests.csproj` | Test | `net8.0` | 2026-11-10, beendet (LTS) | `src/LagerAlt.Kern/LagerAlt.Kern.csproj` |

### Verweis-Kreise

- `src/LagerAlt.Daten/LagerAlt.Daten.csproj` -> `src/LagerAlt.Kern/LagerAlt.Kern.csproj` -> `src/LagerAlt.Daten/LagerAlt.Daten.csproj`

## 2. Pakete und DLL-Verweise

| Paket | Version | Projekt | Herkunft | Bezahlt |
| --- | --- | --- | --- | --- |
| `Dapper` | `2.1.35` | `src/LagerAlt.Daten/LagerAlt.Daten.csproj` | PackageReference | — |
| `DevExpress.Wpf.Core` | `22.2.6` | `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj` | packages.config | DevExpress |
| `Microsoft.NET.Test.Sdk` | `17.12.0` | `tests/LagerAlt.Tests/LagerAlt.Tests.csproj` | PackageReference | — |
| `Newtonsoft.Json` | `13.0.3` | `src/LagerAlt.Daten/LagerAlt.Daten.csproj` | PackageReference | — |
| `Newtonsoft.Json` | `12.0.3` | `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj` | packages.config | — |
| `Newtonsoft.Json` | `12.0.3` | `src/LagerAlt.Kern/LagerAlt.Kern.csproj` | PackageReference | — |
| `org.junit.jupiter:junit-jupiter` | `5.11.4` | `mobile/LagerAlt.Scanner/build.gradle.kts` | Gradle | — |
| `Telerik.UI.for.Blazor` | `6.1.0` | `src/LagerAlt.Web/LagerAlt.Web.csproj` | PackageReference | Telerik |
| `xunit` | `2.9.2` | `tests/LagerAlt.Tests/LagerAlt.Tests.csproj` | PackageReference | — |

### Verschiedene Versionen desselben Pakets

- `Newtonsoft.Json`: `12.0.3` (`src/LagerAlt.Desktop/LagerAlt.Desktop.csproj`, `src/LagerAlt.Kern/LagerAlt.Kern.csproj`); `13.0.3` (`src/LagerAlt.Daten/LagerAlt.Daten.csproj`)

### DLL-Verweise mit HintPath

| DLL | Projekt | HintPath | Status | Bezahlt |
| --- | --- | --- | --- | --- |
| `DevExpress.Xpf.Grid.v22.2` | `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj` | `..\..\lib\DevExpress.Xpf.Grid.v22.2.dll` | **fehlt** | DevExpress |
| `Intern.AltHelfer` | `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj` | `..\..\lib\Intern.AltHelfer.dll` | **fehlt** | — |

### Pakete & DLLs mit bezahlter Lizenz

- **DevExpress**: `DevExpress.Wpf.Core` `22.2.6` in `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj` (packages.config)
- **Telerik**: `Telerik.UI.for.Blazor` `6.1.0` in `src/LagerAlt.Web/LagerAlt.Web.csproj` (PackageReference)
- **DevExpress** (DLL): `DevExpress.Xpf.Grid.v22.2` in `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj` (`..\..\lib\DevExpress.Xpf.Grid.v22.2.dll`, fehlt)

## 3. Warum es vermutlich nicht kompiliert

Statische Einschätzung ohne Build — jeder Punkt ist ein **vermutlicher** Blocker in Prioritätsreihenfolge:

1. **Vermutlich fehlende DLLs (2):**
   - `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj` -> `DevExpress.Xpf.Grid.v22.2` (`..\..\lib\DevExpress.Xpf.Grid.v22.2.dll` fehlt)
   - `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj` -> `Intern.AltHelfer` (`..\..\lib\Intern.AltHelfer.dll` fehlt)
2. **Vermutlich fehlende Projekte (1):**
   - `src/LagerAlt.Daten/LagerAlt.Daten.csproj` -> `..\LagerAlt.Fehlend\LagerAlt.Fehlend.csproj` (erwartet unter `src/LagerAlt.Fehlend/LagerAlt.Fehlend.csproj`)
3. **Vermutlich fehlende Paketquelle für bezahlte Pakete (2):** Gefundene Quellen in `nuget.config`: `nuget.org` (`https://api.nuget.org/v3/index.json`).
   - `DevExpress.Wpf.Core` (DevExpress) in `src/LagerAlt.Desktop/LagerAlt.Desktop.csproj`
   - `Telerik.UI.for.Blazor` (Telerik) in `src/LagerAlt.Web/LagerAlt.Web.csproj`
4. **Vermutlich zirkuläre Projektverweise (1):**
   - `src/LagerAlt.Daten/LagerAlt.Daten.csproj` -> `src/LagerAlt.Kern/LagerAlt.Kern.csproj` -> `src/LagerAlt.Daten/LagerAlt.Daten.csproj`

## 4. SQL im Code und Verbindungszeichenfolgen

| Fundstelle | Art | Tabellen | Zusammensetzung |
| --- | --- | --- | --- |
| `src/LagerAlt.Daten/BestandRepository.cs:8` | SELECT | `dbo.Bestand`, `dbo.Lagerorte` | statisch |
| `src/LagerAlt.Daten/BestandRepository.cs:17` | SELECT | `dbo.Bestand` | **Gefahr (+)** |
| `src/LagerAlt.Daten/BestandRepository.cs:22` | UPDATE | `dbo.Bestand` | **Gefahr ($"")** |
| `src/LagerAlt.Daten/BestandRepository.cs:27` | INSERT | `dbo.Buchungen` | statisch |

### Verbindungszeichenfolgen (nur Ort, kein Inhalt)

| Ort | Quelle | Schlüssel |
| --- | --- | --- |
| `src/LagerAlt.Api/appsettings.json:3` | JSON-Konfiguration | `ConnectionStrings:Default` |
| `src/LagerAlt.Desktop/App.config:4` | XML-Konfiguration | `LagerAltDb` |

## 5. Größte Dateien, Verzweigungen und Risiken

### Größte Dateien

| Datei | Zeilen | Verzweigungen |
| --- | ---: | ---: |
| `src/LagerAlt.Daten/BestandRepository.cs` | 43 | 1 |
| `tests/LagerAlt.Tests/ArtikelLogikTests.cs` | 30 | 0 |
| `src/LagerAlt.Kern/ArtikelLogik.cs` | 26 | 6 |
| `src/LagerAlt.Api/Program.cs` | 13 | 2 |
| `src/LagerAlt.Desktop/MainWindow.xaml.cs` | 13 | 0 |
| `mobile/LagerAlt.Scanner/src/main/kotlin/Scanner.kt` | 10 | 2 |
| `mobile/LagerAlt.Scanner/src/test/kotlin/ScannerTest.kt` | 10 | 0 |
| `src/LagerAlt.Web/Components/BestandListe.razor` | 9 | 0 |
| `src/LagerAlt.Desktop/MainWindow.xaml` | 8 | 0 |

### Dateien mit den meisten Verzweigungen

| Datei | Verzweigungen | Zeilen |
| --- | ---: | ---: |
| `src/LagerAlt.Kern/ArtikelLogik.cs` | 6 | 26 |
| `src/LagerAlt.Api/Program.cs` | 2 | 13 |
| `mobile/LagerAlt.Scanner/src/main/kotlin/Scanner.kt` | 2 | 10 |
| `src/LagerAlt.Daten/BestandRepository.cs` | 1 | 43 |

### Auffällige Muster

- **`async void`** (2):
  - `src/LagerAlt.Desktop/MainWindow.xaml.cs:8` (Speichern_Click)
  - `src/LagerAlt.Web/Components/BestandListe.razor:5` (NeuLaden)
- **Leere `catch`-Blöcke** (1):
  - `src/LagerAlt.Daten/BestandRepository.cs:37`
- **`DateTime.Now`** (1):
  - `src/LagerAlt.Kern/ArtikelLogik.cs:21`
- **`Thread.Sleep`** (1):
  - `src/LagerAlt.Desktop/MainWindow.xaml.cs:10`
- **`.Result` / `.Wait()`** (2):
  - `src/LagerAlt.Daten/BestandRepository.cs:34` (.Wait())
  - `src/LagerAlt.Daten/BestandRepository.cs:35` (.Result)

## 6. Tests

| Projekt | Framework | Test-Dateien | Tests |
| --- | --- | ---: | ---: |
| `mobile/LagerAlt.Scanner/build.gradle.kts` | JUnit | 1 | 1 |
| `tests/LagerAlt.Tests/LagerAlt.Tests.csproj` | xUnit | 1 | 3 |

Gesamt: **4** Tests in **2** Test-Projekten/Bereichen.
