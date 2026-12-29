<#
.SYNOPSIS
    Idempotent Windows 11 workstation bootstrap for the tabularasa workflow.
.DESCRIPTION
    Checks and installs missing tools via winget (and optional .NET global tools) without overwriting
    existing configuration. Safe to run repeatedly.
#>
[CmdletBinding()]
param(
    [switch]$SkipDocker,
    [switch]$IncludeKiota,
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Test-CommandExists {
    param([Parameter(Mandatory)][string]$Name)
    return $null -ne (Get-Command $Name -ErrorAction SilentlyContinue)
}

function Ensure-WingetPackage {
    param(
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)][string]$DisplayName,
        [string]$ProbeCommand = ''
    )

    if ($ProbeCommand -and (Test-CommandExists $ProbeCommand)) {
        Write-Host "[ok] $DisplayName already on PATH ($ProbeCommand)" -ForegroundColor Green
        return
    }

    $installed = winget list --id $Id --exact --accept-source-agreements 2>$null
    if ($LASTEXITCODE -eq 0 -and ($installed -match [regex]::Escape($Id))) {
        Write-Host "[ok] $DisplayName already installed ($Id)" -ForegroundColor Green
        return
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

if (-not (Test-CommandExists 'winget')) {
    throw 'winget is required on Windows 11. Install App Installer from Microsoft Store and re-run.'
}

$packages = @(
    @{ Id = 'Git.Git';                 Name = 'Git';             Cmd = 'git' }
    @{ Id = 'Microsoft.DotNet.SDK.11'; Name = '.NET 11 SDK';     Cmd = 'dotnet' }
    @{ Id = 'astral-sh.uv';            Name = 'uv (Python)';     Cmd = 'uv' }
    @{ Id = 'Gitea.tea';               Name = 'tea (Forgejo)';   Cmd = 'tea' }
    @{ Id = 'Python.Python.3.13';      Name = 'Python 3';        Cmd = 'python' }
)

if (-not $SkipDocker) {
    $packages += @{ Id = 'Docker.DockerDesktop'; Name = 'Docker Desktop'; Cmd = 'docker' }
}

foreach ($pkg in $packages) {
    Ensure-WingetPackage -Id $pkg.Id -DisplayName $pkg.Name -ProbeCommand $pkg.Cmd
}

if ($IncludeKiota) {
    if (Test-CommandExists 'kiota') {
        Write-Host '[ok] Microsoft Kiota already installed' -ForegroundColor Green
    } elseif ($DryRun) {
        Write-Host '[dry-run] would install dotnet tool Microsoft.OpenApi.Kiota' -ForegroundColor Yellow
    } else {
        Write-Host '[install] Microsoft.OpenApi.Kiota...' -ForegroundColor Cyan
        dotnet tool install --global Microsoft.OpenApi.Kiota
    }
}

Write-Host ''
Write-Host 'Next manual steps (once per machine):' -ForegroundColor Cyan
Write-Host '  1. Install & sign in to Google Antigravity App (https://antigravity.google/download)'
Write-Host '  2. Connect Forgejo: tea login add'
Write-Host '  3. Copy docker\.env.example -> docker\.env and start your local test DB'
