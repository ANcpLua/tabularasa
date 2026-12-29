<#
.SYNOPSIS
    Idempotent Windows 11 workstation bootstrap for the tabularasa workflow.
.DESCRIPTION
    First locks any public GitHub template origin (`github.com/ANcpLua/tabularasa`) to a push-blocked
    `vorlage` remote so private inventory/code can never be pushed publicly by mistake.
    Then checks and installs missing free tools via winget and .NET global tools (including RefTrace `ref`)
    without overwriting existing configuration. Safe to run repeatedly from Windows PowerShell 5.1 or pwsh 7.
#>
[CmdletBinding()]
param(
    [ValidateSet('podman', 'docker', 'none')]
    [string]$ContainerRuntime = 'podman',
    [switch]$SkipDocker,
    [switch]$SkipRefTrace,
    [switch]$IncludeKiota,
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Test-CommandExists {
    param([Parameter(Mandatory)][string]$Name)
    return $null -ne (Get-Command $Name -ErrorAction SilentlyContinue)
}

function Protect-TemplateOrigin {
    if (-not (Test-CommandExists 'git')) {
        return
    }
    $repoRoot = Split-Path -Parent $PSScriptRoot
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

function Refresh-SessionPath {
    if ($env:OS -ne 'Windows_NT') {
        return
    }
    $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $userPath    = [Environment]::GetEnvironmentVariable('Path', 'User')
    $parts = @($machinePath, $userPath) | Where-Object { $_ }
    if ($parts.Count -gt 0) {
        $env:Path = $parts -join ';'
    }
}

function Ensure-WingetPackage {
    param(
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)][string]$DisplayName,
        [string]$ProbeCommand = '',
        [scriptblock]$ReadyCheck = $null
    )

    if ($ReadyCheck) {
        if (& $ReadyCheck) {
            Write-Host "[ok] $DisplayName already on PATH ($ProbeCommand)" -ForegroundColor Green
            return
        }
    } elseif ($ProbeCommand -and (Test-CommandExists $ProbeCommand)) {
        Write-Host "[ok] $DisplayName already on PATH ($ProbeCommand)" -ForegroundColor Green
        return
    }

    if (Test-CommandExists 'winget') {
        $installed = winget list --id $Id --exact --accept-source-agreements 2>$null
        if ($LASTEXITCODE -eq 0 -and ($installed -match [regex]::Escape($Id))) {
            Write-Host "[ok] $DisplayName already installed ($Id)" -ForegroundColor Green
            return
        }
    }

    if ($DryRun) {
        Write-Host "[dry-run] would install $DisplayName ($Id)" -ForegroundColor Yellow
        return
    }

    Write-Host "[install] $DisplayName ($Id)..." -ForegroundColor Cyan
    winget install --id $Id --exact --silent --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -ne 0) {
        throw "winget install failed for $Id (exit $LASTEXITCODE)"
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

    if (-not (Test-CommandExists 'dotnet')) {
        throw "dotnet is not on PATH yet. Open a new terminal window and re-run .\scripts\bootstrap.ps1."
    }

    Write-Host "[install] $DisplayName ($PackageId)..." -ForegroundColor Cyan
    dotnet tool install --global $PackageId
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet tool install failed for $PackageId (exit $LASTEXITCODE)"
    }
}

# Step 0 (before winget): lock public GitHub template origin so accidental pushes cannot leak private data.
Protect-TemplateOrigin

if (-not $DryRun -and -not (Test-CommandExists 'winget')) {
    throw 'winget is required on Windows 11. Install App Installer from Microsoft Store and re-run.'
}

if ($SkipDocker) {
    $ContainerRuntime = 'none'
}

$packages = @(
    @{ Id = 'Git.Git';                 Name = 'Git';            Cmd = 'git';    Check = $null }
    @{ Id = 'Microsoft.PowerShell';    Name = 'PowerShell 7';   Cmd = 'pwsh';   Check = $null }
    @{ Id = 'Microsoft.DotNet.SDK.11'; Name = '.NET 11 SDK';    Cmd = 'dotnet'; Check = $null }
    @{ Id = 'astral-sh.uv';            Name = 'uv (Python)';    Cmd = 'uv';     Check = $null }
    @{ Id = 'Gitea.tea';               Name = 'tea (Forgejo)';  Cmd = 'tea';    Check = $null }
    @{ Id = 'Python.Python.3.13';      Name = 'Python 3';       Cmd = 'python'; Check = { Test-Python3Ready } }
)

switch ($ContainerRuntime) {
    'podman' { $packages += @{ Id = 'RedHat.Podman';        Name = 'Podman';         Cmd = 'podman'; Check = $null } }
    'docker' { $packages += @{ Id = 'Docker.DockerDesktop'; Name = 'Docker Desktop'; Cmd = 'docker'; Check = $null } }
    'none'   { Write-Host '[skip] Container runtime installation skipped.' -ForegroundColor Yellow }
}

foreach ($pkg in $packages) {
    Ensure-WingetPackage -Id $pkg.Id -DisplayName $pkg.Name -ProbeCommand $pkg.Cmd -ReadyCheck $pkg.Check
}

# Reload Machine + User PATH so tools just installed by winget (such as dotnet) are visible in this window.
Refresh-SessionPath

if (-not $SkipRefTrace) {
    Ensure-DotNetTool -PackageId 'RefTrace' -CommandName 'ref' -DisplayName 'RefTrace (ref CLI)'
}

if ($IncludeKiota) {
    Ensure-DotNetTool -PackageId 'Microsoft.OpenApi.Kiota' -CommandName 'kiota' -DisplayName 'Microsoft Kiota'
}

Write-Host ''
Write-Host 'Next manual steps (once per machine):' -ForegroundColor Cyan
Write-Host '  1. Verify remotes (origin must be private Forgejo, vorlage push-blocked): git remote -v'
Write-Host '  2. Open a new PowerShell 7 (pwsh) window so all newly installed tools are on PATH'
Write-Host '  3. Install & sign in to Google Antigravity App (https://antigravity.google/download)'
Write-Host '  4. Enable long Git paths: git config --global core.longpaths true'
Write-Host '  5. Connect Forgejo: git ls-remote <your-forgejo-repo> (or tea login add)'
Write-Host '  6. Copy docker\.env.example -> docker\.env and start your local test DB (podman compose / docker compose)'
