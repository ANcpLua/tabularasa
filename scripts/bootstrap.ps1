<#
.SYNOPSIS
    Idempotent Windows 11 workstation bootstrap for the tabularasa workflow.
.DESCRIPTION
    First locks any public GitHub template origin (`github.com/ANcpLua/tabularasa`) to a push-blocked
    `vorlage` remote so private inventory/code can never be pushed publicly by mistake.
    Then checks for Git, .NET 10 SDK (or newer via `dotnet --list-sdks`), PowerShell 7, and Python 3.
    No container runtime (Docker/Podman) is required by default because the API runs with SQLite.
    If winget is missing, blocked, or lacks admin rights, the script does not abort; it finishes
    checking all tools and prints how to install each missing tool without admin rights.
    Compatible with Windows PowerShell 5.1 and PowerShell 7 (pwsh).
#>
[CmdletBinding()]
param(
    [ValidateSet('none', 'podman', 'docker')]
    [string]$ContainerRuntime = 'none',
    [switch]$SkipDocker,
    [switch]$SkipRefTrace,
    [switch]$IncludeKiota,
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$script:MissingTools = New-Object System.Collections.ArrayList

function Add-MissingTool {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)][string]$Hint
    )
    [void]$script:MissingTools.Add(@{ Name = $Name; Id = $Id; Hint = $Hint })
}

function Test-CommandExists {
    param([Parameter(Mandatory)][string]$Name)
    return $null -ne (Get-Command $Name -ErrorAction SilentlyContinue)
}

function Test-IsAdmin {
    if ($env:OS -ne 'Windows_NT') {
        return $false
    }
    try {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object Security.Principal.WindowsPrincipal($identity)
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch {
        return $false
    }
}

function Protect-TemplateOrigin {
    if (-not (Test-CommandExists 'git')) {
        return
    }
    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $remotes = @(& git -C $repoRoot remote 2>$null)
        if ($LASTEXITCODE -ne 0) {
            return
        }
        $hasOrigin = $remotes -contains 'origin'
        $hasVorlage = $remotes -contains 'vorlage'
        if (-not $hasOrigin) {
            return
        }
        $originUrl = ((& git -C $repoRoot remote get-url origin 2>$null) -join '').Trim()
        if ($LASTEXITCODE -ne 0 -or -not $originUrl) {
            return
        }
    } finally {
        $ErrorActionPreference = $prevEap
    }

    if ($originUrl -notmatch '(?i)github\.com[:/]ANcpLua/tabularasa(\.git)?/?$') {
        return
    }

    if ($hasVorlage) {
        if ($DryRun) {
            Write-Host "[dry-run] origin still points to public template ($originUrl); would block push URL on origin" -ForegroundColor Yellow
            return
        }
        & git -C $repoRoot remote set-url --push origin GESPERRT-oeffentliches-GitHub
        if ($LASTEXITCODE -ne 0) { throw "Failed to block push URL on origin (exit $LASTEXITCODE)" }
        Write-Host "[lock] Push to public GitHub template blocked on 'origin'. Repoint 'origin' to your private Forgejo repo." -ForegroundColor Yellow
        return
    }

    if ($DryRun) {
        Write-Host "[dry-run] would rename origin ($originUrl) -> vorlage and block push to public GitHub" -ForegroundColor Yellow
        return
    }

    & git -C $repoRoot remote rename origin vorlage
    if ($LASTEXITCODE -ne 0) { throw "git remote rename origin vorlage failed (exit $LASTEXITCODE)" }
    & git -C $repoRoot remote set-url --push vorlage GESPERRT-oeffentliches-GitHub
    if ($LASTEXITCODE -ne 0) { throw "git remote set-url --push vorlage failed (exit $LASTEXITCODE)" }
    Write-Host "[lock] Renamed public GitHub origin -> 'vorlage' with push blocked (GESPERRT-oeffentliches-GitHub). Add your private Forgejo repo via: git remote add origin <URL>" -ForegroundColor Yellow
}

function Test-Python3Ready {
    if (-not (Test-CommandExists 'python')) {
        return $false
    }
    $prevEap = $ErrorActionPreference
    try {
        # Windows ships a python.exe Store alias that Get-Command finds; verify a real Python 3 runtime.
        $ErrorActionPreference = 'Continue'
        $out = (& python --version 2>&1) -join ' '
        return ($LASTEXITCODE -eq 0) -and ($out -match '^Python 3\.')
    } catch {
        return $false
    } finally {
        $ErrorActionPreference = $prevEap
    }
}

function Test-DotNetSdkReady {
    param([int]$MinimumMajor = 10)
    if (-not (Test-CommandExists 'dotnet')) {
        return $false
    }
    $prevEap = $ErrorActionPreference
    try {
        # An older .NET 8 SDK already puts `dotnet` on PATH; inspect installed SDK versions explicitly.
        $ErrorActionPreference = 'Continue'
        $lines = @(& dotnet --list-sdks 2>$null)
        if ($LASTEXITCODE -ne 0) {
            return $false
        }
        foreach ($line in $lines) {
            if ($line -match '^\s*(\d+)\.\d+\.\d+') {
                if ([int]$Matches[1] -ge $MinimumMajor) {
                    return $true
                }
            }
        }
        return $false
    } catch {
        return $false
    } finally {
        $ErrorActionPreference = $prevEap
    }
}

function Refresh-SessionPath {
    if ($env:OS -ne 'Windows_NT') {
        return
    }
    $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $userPath    = [Environment]::GetEnvironmentVariable('Path', 'User')
    # What this session put in front (a .NET 10 of the user before the machine's .NET 8) stays in front.
    $known = @($env:Path -split ';' | Where-Object { $_ })
    $new = @("$machinePath;$userPath" -split ';' | Where-Object { $_ -and ($known -notcontains $_) })
    $env:Path = ($known + $new) -join ';'
}

function Ensure-WingetPackage {
    param(
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)][string]$DisplayName,
        [string]$ProbeCommand = '',
        [scriptblock]$ReadyCheck = $null,
        [bool]$SupportsUserScope = $false,
        [Parameter(Mandatory)][string]$ManualHint
    )

    if ($ReadyCheck) {
        if (& $ReadyCheck) {
            Write-Host "[ok] $DisplayName ready ($ProbeCommand)" -ForegroundColor Green
            return
        }
    } elseif ($ProbeCommand -and (Test-CommandExists $ProbeCommand)) {
        Write-Host "[ok] $DisplayName already on PATH ($ProbeCommand)" -ForegroundColor Green
        return
    }

    if (-not (Test-CommandExists 'winget')) {
        if ($DryRun) {
            Write-Host "[dry-run] $DisplayName ($Id) missing; winget unavailable (manual install required)" -ForegroundColor Yellow
        } else {
            Write-Host "[missing] $DisplayName ($Id): winget not available" -ForegroundColor Yellow
        }
        Add-MissingTool -Name $DisplayName -Id $Id -Hint $ManualHint
        return
    }

    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        # Pin --source winget so corporate TLS proxies blocking msstore (0x8a15005e) do not fail the lookup.
        $installed = (& winget list --id $Id --exact --source winget --accept-source-agreements 2>$null) -join "`n"
        if ($LASTEXITCODE -eq 0 -and ($installed -match [regex]::Escape($Id))) {
            Write-Host "[ok] $DisplayName already installed ($Id)" -ForegroundColor Green
            return
        }
    } catch {
        # winget may be blocked by policy or offline; fall through to install/manual fallback.
    } finally {
        $ErrorActionPreference = $prevEap
    }

    if ($DryRun) {
        Write-Host "[dry-run] would install $DisplayName ($Id)" -ForegroundColor Yellow
        return
    }

    $wingetArgs = @(
        'install', '--id', $Id, '--exact', '--source', 'winget', '--silent',
        '--accept-package-agreements', '--accept-source-agreements'
    )
    if ($SupportsUserScope -and ($env:OS -eq 'Windows_NT') -and (-not (Test-IsAdmin))) {
        $wingetArgs += @('--scope', 'user')
    }

    Write-Host "[install] $DisplayName ($Id)..." -ForegroundColor Cyan
    $prevEap = $ErrorActionPreference
    $exitCode = 1
    try {
        $ErrorActionPreference = 'Continue'
        & winget @wingetArgs
        $exitCode = $LASTEXITCODE
    } catch {
        $exitCode = 1
    } finally {
        $ErrorActionPreference = $prevEap
    }

    # 0x8A15002B (-1978335189): UPDATE_NOT_APPLICABLE ("already installed, no applicable upgrade")
    # 0x8A150061 (-1978335135): PACKAGE_ALREADY_INSTALLED
    if (@(-1978335189, -1978335135) -contains $exitCode) {
        Write-Host "[ok] $DisplayName already installed ($Id)" -ForegroundColor Green
        return
    }

    if ($exitCode -ne 0) {
        Write-Host "[warn] winget install failed for $DisplayName ($Id, exit $exitCode); see manual steps below." -ForegroundColor Yellow
        Add-MissingTool -Name $DisplayName -Id $Id -Hint $ManualHint
    }
}

function Ensure-DotNetTool {
    param(
        [Parameter(Mandatory)][string]$PackageId,
        [Parameter(Mandatory)][string]$CommandName,
        [Parameter(Mandatory)][string]$DisplayName
    )

    if (Test-CommandExists $CommandName) {
        Write-Host "[ok] $DisplayName already on PATH ($CommandName)" -ForegroundColor Green
        return
    }

    if ($DryRun) {
        Write-Host "[dry-run] would install dotnet global tool $PackageId ($CommandName)" -ForegroundColor Yellow
        return
    }

    if (-not (Test-DotNetSdkReady)) {
        Write-Host "[warn] $DisplayName skipped until .NET 10 SDK is on PATH." -ForegroundColor Yellow
        Add-MissingTool -Name $DisplayName -Id $PackageId -Hint "After installing .NET 10 SDK, run: dotnet tool install --global $PackageId (optional; needs NuGet access)."
        return
    }

    Write-Host "[install] $DisplayName ($PackageId)..." -ForegroundColor Cyan
    $prevEap = $ErrorActionPreference
    $exitCode = 1
    try {
        $ErrorActionPreference = 'Continue'
        & dotnet tool install --global $PackageId
        $exitCode = $LASTEXITCODE
    } catch {
        $exitCode = 1
    } finally {
        $ErrorActionPreference = $prevEap
    }

    if ($exitCode -ne 0) {
        Write-Host "[warn] dotnet tool install failed for $PackageId (exit $exitCode); continuing." -ForegroundColor Yellow
        Add-MissingTool -Name $DisplayName -Id $PackageId -Hint "Optional tool; run 'dotnet tool install --global $PackageId' once NuGet is reachable."
    }
}

function Ensure-LocalDotNetTools {
    $manifest = Join-Path $repoRoot '.config/dotnet-tools.json'
    if (-not (Test-Path $manifest)) {
        return
    }

    if ($DryRun) {
        Write-Host '[dry-run] would restore local dotnet tools from .config/dotnet-tools.json (kiota)' -ForegroundColor Yellow
        return
    }

    if (-not (Test-DotNetSdkReady)) {
        Write-Host '[warn] Local dotnet tools (kiota) skipped until .NET 10 SDK is on PATH.' -ForegroundColor Yellow
        Add-MissingTool -Name 'Local .NET tools (kiota)' -Id '.config/dotnet-tools.json' -Hint 'After installing .NET 10 SDK, run: dotnet tool restore (or scripts\pakete.ps1 -Use <folder> offline).'
        return
    }

    Write-Host '[restore] Local dotnet tools (.config/dotnet-tools.json)...' -ForegroundColor Cyan
    $prevEap = $ErrorActionPreference
    $exitCode = 1
    try {
        $ErrorActionPreference = 'Continue'
        Push-Location $repoRoot
        try {
            & dotnet tool restore
            $exitCode = $LASTEXITCODE
        } finally {
            Pop-Location
        }
    } catch {
        $exitCode = 1
    } finally {
        $ErrorActionPreference = $prevEap
    }

    if ($exitCode -ne 0) {
        Write-Host "[warn] dotnet tool restore failed (exit $exitCode); continuing." -ForegroundColor Yellow
        Add-MissingTool -Name 'Local .NET tools (kiota)' -Id '.config/dotnet-tools.json' -Hint 'Run scripts\pakete.ps1 -Use <folder> when offline, then run: dotnet tool restore'
    }
}

# Step 0 (before winget): lock public GitHub template origin so accidental pushes cannot leak private data.
Protect-TemplateOrigin

if ($SkipDocker) {
    $ContainerRuntime = 'none'
}

$packages = @(
    @{
        Id        = 'Git.Git'
        Name      = 'Git'
        Cmd       = 'git'
        Check     = $null
        UserScope = $true
        Hint      = 'Download PortableGit (64-bit) from https://git-scm.com/downloads/win, extract to %LOCALAPPDATA%\Programs\Git, and add %LOCALAPPDATA%\Programs\Git\cmd to User PATH.'
    }
    @{
        Id        = 'Microsoft.DotNet.SDK.10'
        Name      = '.NET 10 SDK'
        Cmd       = 'dotnet'
        Check     = { Test-DotNetSdkReady -MinimumMajor 10 }
        UserScope = $false
        Hint      = 'Install into user folder without admin: Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile "$env:TEMP\dotnet-install.ps1"; & "$env:TEMP\dotnet-install.ps1" -Channel 10.0 -InstallDir "$env:LOCALAPPDATA\Microsoft\dotnet" (if .NET 8 is installed system-wide, prepend $env:LOCALAPPDATA\Microsoft\dotnet ahead of C:\Program Files\dotnet in PATH and set DOTNET_ROOT).'
    }
    @{
        Id        = 'Microsoft.PowerShell'
        Name      = 'PowerShell 7 (recommended)'
        Cmd       = 'pwsh'
        Check     = $null
        UserScope = $true
        Hint      = 'Run winget install --id Microsoft.PowerShell --exact --source winget --scope user, or extract the win-x64 portable ZIP from https://github.com/PowerShell/PowerShell/releases into %LOCALAPPDATA%\Programs\PowerShell and add it to User PATH.'
    }
    @{
        Id        = 'Python.Python.3.13'
        Name      = 'Python 3'
        Cmd       = 'python'
        Check     = { Test-Python3Ready }
        UserScope = $true
        Hint      = 'Run "python" in PowerShell to install Python 3 from Microsoft Store (no admin rights needed), or run the per-user installer from https://www.python.org/downloads/windows/.'
    }
)

switch ($ContainerRuntime) {
    'podman' {
        $packages += @{
            Id        = 'RedHat.Podman'
            Name      = 'Podman (optional)'
            Cmd       = 'podman'
            Check     = $null
            UserScope = $false
            Hint      = 'Optional only for local SQL Server/PostgreSQL containers. The API runs without containers using SQLite.'
        }
    }
    'docker' {
        $packages += @{
            Id        = 'Docker.DockerDesktop'
            Name      = 'Docker Desktop (optional)'
            Cmd       = 'docker'
            Check     = $null
            UserScope = $false
            Hint      = 'Optional only for local SQL Server/PostgreSQL containers. The API runs without containers using SQLite.'
        }
    }
    'none' {
        Write-Host '[info] No container runtime required (API runs with SQLite by default).' -ForegroundColor DarkGray
    }
}

foreach ($pkg in $packages) {
    Ensure-WingetPackage `
        -Id $pkg.Id `
        -DisplayName $pkg.Name `
        -ProbeCommand $pkg.Cmd `
        -ReadyCheck $pkg.Check `
        -SupportsUserScope $pkg.UserScope `
        -ManualHint $pkg.Hint
}

# Reload Machine + User PATH so tools just installed by winget (such as dotnet) are visible in this window.
Refresh-SessionPath

Ensure-LocalDotNetTools

if (-not $SkipRefTrace) {
    Ensure-DotNetTool -PackageId 'RefTrace' -CommandName 'ref' -DisplayName 'RefTrace (ref CLI)'
}

if ($IncludeKiota -and (-not (Test-Path (Join-Path $repoRoot '.config/dotnet-tools.json')))) {
    Ensure-DotNetTool -PackageId 'Microsoft.OpenApi.Kiota' -CommandName 'kiota' -DisplayName 'Microsoft Kiota'
}

if ($script:MissingTools.Count -gt 0) {
    Write-Host ''
    Write-Host 'Missing tools (how to install without admin rights):' -ForegroundColor Yellow
    foreach ($item in $script:MissingTools) {
        Write-Host ("  - {0}: {1}" -f $item.Name, $item.Hint)
    }
}

Write-Host ''
Write-Host 'Next steps:' -ForegroundColor Cyan
Write-Host '  1. Verify remotes (origin must be private Forgejo, vorlage push-blocked): git remote -v'
Write-Host '  2. Open a new terminal window if PATH was updated'
Write-Host '  3. Without nuget.org: .\scripts\pakete.ps1 -Use <package-folder> (see docs/windows.md)'
Write-Host '  4. Run tests: dotnet test --solution tabularasa.slnx'
Write-Host '     and Python tests: python -m unittest discover -s tests'
Write-Host '  5. Start API (uses SQLite, no Docker/Podman needed): dotnet run --project src/Tabularasa.Api'
Write-Host '  6. Enable long Git paths: git config --global core.longpaths true'
