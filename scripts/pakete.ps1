<#
.SYNOPSIS
    Collects all NuGet packages of the solution for offline use, or configures nuget.config to use them.
.DESCRIPTION
    Collect mode (default): restores tabularasa.slnx (direct, transitive, targeting packs, and MSBuild SDKs
    from global.json) plus local dotnet tools (.config/dotnet-tools.json, including Kiota) into an isolated
    temporary cache and copies every canonical <id>.<version>.nupkg into the target folder.
    Use mode (-Use): writes nuget.config in the repository root with the given folder as the sole NuGet
    source so restore, build, test, and dotnet tool restore work without nuget.org.
    Compatible with Windows PowerShell 5.1 and PowerShell 7 (pwsh).
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Path = '',
    [switch]$Use,
    [string]$Source = 'https://api.nuget.org/v3/index.json',
    [string[]]$Runtime = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot 'tabularasa.slnx'
$globalJsonPath = Join-Path $repoRoot 'global.json'
$toolManifestPath = Join-Path (Join-Path $repoRoot '.config') 'dotnet-tools.json'
$repoNuGetConfig = Join-Path $repoRoot 'nuget.config'

if (-not $Path) {
    $parentDir = Split-Path -Parent $repoRoot
    $Path = Join-Path $parentDir 'tabularasa-pakete'
}

function Resolve-FullPath {
    param([Parameter(Mandatory)][string]$InputPath)
    if ([System.IO.Path]::IsPathRooted($InputPath)) {
        return [System.IO.Path]::GetFullPath($InputPath)
    }
    return [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $InputPath))
}

function Write-Utf8NoBom {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string]$Content
    )
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($FilePath, $Content, $utf8NoBom)
}

function Invoke-DotNetChecked {
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$WorkingDirectory
    )
    $prevEap = $ErrorActionPreference
    $exitCode = 1
    try {
        $ErrorActionPreference = 'Continue'
        Push-Location $WorkingDirectory
        try {
            & dotnet @Arguments
            $exitCode = $LASTEXITCODE
        } finally {
            Pop-Location
        }
    } finally {
        $ErrorActionPreference = $prevEap
    }
    if ($exitCode -ne 0) {
        $cmdText = 'dotnet ' + ($Arguments -join ' ')
        throw "Command failed with exit code ${exitCode}: $cmdText"
    }
}

function Get-DeclaredMsBuildSdks {
    $result = @{}
    if (-not (Test-Path -LiteralPath $globalJsonPath)) {
        return $result
    }
    $json = Get-Content -LiteralPath $globalJsonPath -Raw | ConvertFrom-Json
    if ($null -eq $json) {
        return $result
    }
    $sdksProp = $json.PSObject.Properties['msbuild-sdks']
    if ($null -eq $sdksProp -or $null -eq $sdksProp.Value) {
        return $result
    }
    foreach ($prop in $sdksProp.Value.PSObject.Properties) {
        $result[$prop.Name] = [string]$prop.Value
    }
    return $result
}

function Get-DeclaredDotNetTools {
    $result = @{}
    if (-not (Test-Path -LiteralPath $toolManifestPath)) {
        return $result
    }
    $json = Get-Content -LiteralPath $toolManifestPath -Raw | ConvertFrom-Json
    if ($null -eq $json) {
        return $result
    }
    $toolsProp = $json.PSObject.Properties['tools']
    if ($null -eq $toolsProp -or $null -eq $toolsProp.Value) {
        return $result
    }
    foreach ($prop in $toolsProp.Value.PSObject.Properties) {
        $verProp = $prop.Value.PSObject.Properties['version']
        if ($null -ne $verProp -and $verProp.Value) {
            $result[$prop.Name] = [string]$verProp.Value
        }
    }
    return $result
}

$targetDir = Resolve-FullPath -InputPath $Path

if ($Use) {
    if (-not (Test-Path -LiteralPath $targetDir -PathType Container)) {
        throw "Package folder does not exist: $targetDir"
    }
    $existingPackages = @(Get-ChildItem -LiteralPath $targetDir -Filter '*.nupkg' -File)
    if ($existingPackages.Count -eq 0) {
        throw "Package folder contains no .nupkg files: $targetDir"
    }

    $escapedPath = [System.Security.SecurityElement]::Escape($targetDir)
    $xml = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="tabularasa-lokal" value="$escapedPath" />
  </packageSources>
  <packageSourceMapping>
    <clear />
  </packageSourceMapping>
  <disabledPackageSources>
    <clear />
  </disabledPackageSources>
</configuration>
"@
    Write-Utf8NoBom -FilePath $repoNuGetConfig -Content ($xml + "`n")

    Write-Host "[ok] Configured $repoNuGetConfig with sole source: $targetDir ($($existingPackages.Count) packages)" -ForegroundColor Green
    Write-Host '[info] Keep this machine-specific nuget.config uncommitted; delete it to return to default NuGet sources.' -ForegroundColor DarkGray
    Write-Host ''
    Write-Host 'Next steps (offline):' -ForegroundColor Cyan
    Write-Host '  1. dotnet restore tabularasa.slnx'
    Write-Host '  2. dotnet tool restore'
    Write-Host '  3. dotnet test --solution tabularasa.slnx'
    exit 0
}

if (-not (Get-Command 'dotnet' -ErrorAction SilentlyContinue)) {
    throw 'dotnet CLI is not on PATH. Install .NET 10 SDK first.'
}
if (-not (Test-Path -LiteralPath $solutionPath)) {
    throw "Solution file not found: $solutionPath"
}

if (-not (Test-Path -LiteralPath $targetDir -PathType Container)) {
    [void](New-Item -Path $targetDir -ItemType Directory -Force)
}

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('tabularasa-pakete-' + [Guid]::NewGuid().ToString('N'))
$tempPackages = Join-Path $tempRoot 'packages'
$tempHttp = Join-Path $tempRoot 'http'
$tempHome = Join-Path $tempRoot 'home'
$tempArtifacts = Join-Path $tempRoot 'artifacts' # else obj/ in the repository points to the folder that is deleted at the end
$tempCollectConfig = Join-Path $tempRoot 'nuget.collect.config'

$envNames = @(
    'NUGET_PACKAGES',
    'NUGET_HTTP_CACHE_PATH',
    'DOTNET_CLI_HOME',
    'DOTNET_NOLOGO',
    'DOTNET_SKIP_FIRST_TIME_EXPERIENCE',
    'DOTNET_CLI_TELEMETRY_OPTOUT',
    'MSBUILDDISABLENODEREUSE'
)
$savedEnv = @{}
foreach ($name in $envNames) {
    $savedEnv[$name] = [System.Environment]::GetEnvironmentVariable($name, 'Process')
}

$backupNuGetConfig = $null
try {
    [void](New-Item -Path $tempPackages -ItemType Directory -Force)
    [void](New-Item -Path $tempHttp -ItemType Directory -Force)
    [void](New-Item -Path $tempHome -ItemType Directory -Force)

    $escapedPackages = [System.Security.SecurityElement]::Escape($tempPackages)
    $escapedSource = [System.Security.SecurityElement]::Escape($Source)
    $collectXml = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config>
    <add key="globalPackagesFolder" value="$escapedPackages" />
  </config>
  <packageSources>
    <clear />
    <add key="collect-source" value="$escapedSource" />
  </packageSources>
  <packageSourceMapping>
    <clear />
  </packageSourceMapping>
  <disabledPackageSources>
    <clear />
  </disabledPackageSources>
</configuration>
"@
    Write-Utf8NoBom -FilePath $tempCollectConfig -Content ($collectXml + "`n")

    # If an offline nuget.config already exists in the repo, MSBuild's NuGetSdkResolver reads it
    # before --configfile applies; park it during collection and restore it in finally.
    if (Test-Path -LiteralPath $repoNuGetConfig) {
        $backupNuGetConfig = Join-Path $tempRoot 'repo.nuget.config.bak'
        Move-Item -LiteralPath $repoNuGetConfig -Destination $backupNuGetConfig -Force
    }

    [System.Environment]::SetEnvironmentVariable('NUGET_PACKAGES', $tempPackages, 'Process')
    [System.Environment]::SetEnvironmentVariable('NUGET_HTTP_CACHE_PATH', $tempHttp, 'Process')
    [System.Environment]::SetEnvironmentVariable('DOTNET_CLI_HOME', $tempHome, 'Process')
    [System.Environment]::SetEnvironmentVariable('DOTNET_NOLOGO', '1', 'Process')
    [System.Environment]::SetEnvironmentVariable('DOTNET_SKIP_FIRST_TIME_EXPERIENCE', '1', 'Process')
    [System.Environment]::SetEnvironmentVariable('DOTNET_CLI_TELEMETRY_OPTOUT', '1', 'Process')
    [System.Environment]::SetEnvironmentVariable('MSBUILDDISABLENODEREUSE', '1', 'Process')

    Write-Host "[collect] Restoring solution packages from $Source..." -ForegroundColor Cyan
    Invoke-DotNetChecked -Arguments @('restore', $solutionPath, '--artifacts-path', $tempArtifacts, '--configfile', $tempCollectConfig, '--force', '--no-http-cache', '-nr:false') -WorkingDirectory $repoRoot

    foreach ($rid in $Runtime) {
        if (-not $rid) {
            continue
        }
        Write-Host "[collect] Restoring runtime packages for $rid..." -ForegroundColor Cyan
        Invoke-DotNetChecked -Arguments @('restore', $solutionPath, '--artifacts-path', $tempArtifacts, '--configfile', $tempCollectConfig, '--runtime', $rid, '--force', '--no-http-cache', '-nr:false') -WorkingDirectory $repoRoot
    }

    if (Test-Path -LiteralPath $toolManifestPath) {
        Write-Host '[collect] Restoring local dotnet tools (.config/dotnet-tools.json)...' -ForegroundColor Cyan
        Invoke-DotNetChecked -Arguments @('tool', 'restore', '--configfile', $tempCollectConfig, '--no-http-cache') -WorkingDirectory $repoRoot
    }

    # Ensure every MSBuild SDK declared in global.json is present in the cache even if not yet referenced.
    $declaredSdks = Get-DeclaredMsBuildSdks
    foreach ($sdkId in $declaredSdks.Keys) {
        $sdkVer = $declaredSdks[$sdkId]
        $expectedSdkDir = Join-Path (Join-Path $tempPackages $sdkId.ToLowerInvariant()) $sdkVer.ToLowerInvariant()
        if (-not (Test-Path -LiteralPath $expectedSdkDir)) {
            Write-Host "[collect] Fetching unreferenced MSBuild SDK $sdkId ($sdkVer)..." -ForegroundColor Cyan
            $probeDir = Join-Path $tempRoot ('sdk-' + $sdkId.ToLowerInvariant())
            [void](New-Item -Path $probeDir -ItemType Directory -Force)
            $probeProj = Join-Path $probeDir 'probe.csproj'
            $probeXml = "<Project Sdk=""Microsoft.NET.Sdk""><PropertyGroup><TargetFramework>net10.0</TargetFramework><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageReference Include=""$sdkId"" Version=""$sdkVer"" /></ItemGroup></Project>"
            Write-Utf8NoBom -FilePath $probeProj -Content $probeXml
            Invoke-DotNetChecked -Arguments @('restore', $probeProj, '--configfile', $tempCollectConfig, '--force', '--no-http-cache', '-nr:false') -WorkingDirectory $probeDir
        }
    }

    # Copy only canonical <id>/<version>/<id>.<version>.nupkg files (avoids inner duplicate .nupkg files).
    $copiedCount = 0
    $packageDirs = @(Get-ChildItem -LiteralPath $tempPackages -Directory)
    foreach ($idDir in $packageDirs) {
        if ($idDir.Name.StartsWith('.')) {
            continue
        }
        $versionDirs = @(Get-ChildItem -LiteralPath $idDir.FullName -Directory)
        foreach ($verDir in $versionDirs) {
            $canonicalName = ($idDir.Name + '.' + $verDir.Name + '.nupkg').ToLowerInvariant()
            $nupkgFiles = @(Get-ChildItem -LiteralPath $verDir.FullName -Filter '*.nupkg' -File)
            foreach ($file in $nupkgFiles) {
                if ($file.Name.ToLowerInvariant() -eq $canonicalName) {
                    Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $targetDir $file.Name) -Force
                    $copiedCount++
                }
            }
        }
    }

    if ($copiedCount -eq 0) {
        throw "No .nupkg files were collected into $targetDir."
    }

    # Verify every declared MSBuild SDK and local tool landed in the output folder.
    $collectedNames = @{}
    foreach ($f in @(Get-ChildItem -LiteralPath $targetDir -Filter '*.nupkg' -File)) {
        $collectedNames[$f.Name.ToLowerInvariant()] = $true
    }

    foreach ($sdkId in $declaredSdks.Keys) {
        $sdkFile = ($sdkId + '.' + $declaredSdks[$sdkId] + '.nupkg').ToLowerInvariant()
        if (-not $collectedNames.ContainsKey($sdkFile)) {
            throw "Expected MSBuild SDK package missing from output: $sdkFile"
        }
    }

    $declaredTools = Get-DeclaredDotNetTools
    foreach ($toolId in $declaredTools.Keys) {
        $toolFile = ($toolId + '.' + $declaredTools[$toolId] + '.nupkg').ToLowerInvariant()
        if (-not $collectedNames.ContainsKey($toolFile)) {
            throw "Expected local dotnet tool package missing from output: $toolFile"
        }
    }

    $totalBytes = 0L
    foreach ($f in @(Get-ChildItem -LiteralPath $targetDir -Filter '*.nupkg' -File)) {
        $totalBytes += $f.Length
    }
    $totalMb = [Math]::Round($totalBytes / 1MB, 1)

    Write-Host "[ok] Collected $copiedCount packages ($totalMb MB) into $targetDir" -ForegroundColor Green
    Write-Host ''
    Write-Host 'On the offline laptop, run:' -ForegroundColor Cyan
    Write-Host "  .\scripts\pakete.ps1 -Use `"$targetDir`""
} finally {
    if ($null -ne $backupNuGetConfig -and (Test-Path -LiteralPath $backupNuGetConfig)) {
        Move-Item -LiteralPath $backupNuGetConfig -Destination $repoNuGetConfig -Force
    }
    foreach ($name in $envNames) {
        [System.Environment]::SetEnvironmentVariable($name, $savedEnv[$name], 'Process')
    }
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
