<#
.SYNOPSIS
    Idempotent Windows 11 workstation bootstrap for the tabularasa workflow.
.DESCRIPTION
    Checks and installs missing free tools via winget and .NET global tools (including RefTrace `ref`)
    without overwriting existing configuration. Safe to run repeatedly.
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

    Write-Host "[install] $DisplayName ($PackageId)..." -ForegroundColor Cyan
    dotnet tool install --global $PackageId
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet tool install failed for $PackageId (exit $LASTEXITCODE)"
    }
}

if (-not $DryRun -and -not (Test-CommandExists 'winget')) {
    throw 'winget is required on Windows 11. Install App Installer from Microsoft Store and re-run.'
}

if ($SkipDocker) {
    $ContainerRuntime = 'none'
}

$packages = @(
    @{ Id = 'Git.Git';                 Name = 'Git';            Cmd = 'git' }
    @{ Id = 'Microsoft.PowerShell';    Name = 'PowerShell 7';   Cmd = 'pwsh' }
    @{ Id = 'Microsoft.DotNet.SDK.11'; Name = '.NET 11 SDK';    Cmd = 'dotnet' }
    @{ Id = 'astral-sh.uv';            Name = 'uv (Python)';    Cmd = 'uv' }
    @{ Id = 'Gitea.tea';               Name = 'tea (Forgejo)';  Cmd = 'tea' }
    @{ Id = 'Python.Python.3.13';      Name = 'Python 3';       Cmd = 'python' }
)

switch ($ContainerRuntime) {
    'podman' { $packages += @{ Id = 'RedHat.Podman';        Name = 'Podman';         Cmd = 'podman' } }
    'docker' { $packages += @{ Id = 'Docker.DockerDesktop'; Name = 'Docker Desktop'; Cmd = 'docker' } }
    'none'   { Write-Host '[skip] Container runtime installation skipped.' -ForegroundColor Yellow }
}

foreach ($pkg in $packages) {
    Ensure-WingetPackage -Id $pkg.Id -DisplayName $pkg.Name -ProbeCommand $pkg.Cmd
}

if (-not $SkipRefTrace) {
    Ensure-DotNetTool -PackageId 'RefTrace' -CommandName 'ref' -DisplayName 'RefTrace (ref CLI)'
}

if ($IncludeKiota) {
    Ensure-DotNetTool -PackageId 'Microsoft.OpenApi.Kiota' -CommandName 'kiota' -DisplayName 'Microsoft Kiota'
}

Write-Host ''
Write-Host 'Next manual steps (once per machine):' -ForegroundColor Cyan
Write-Host '  1. Install & sign in to Google Antigravity App (https://antigravity.google/download)'
Write-Host '  2. Enable long Git paths: git config --global core.longpaths true'
Write-Host '  3. Connect Forgejo: git ls-remote <your-forgejo-repo> (or tea login add)'
Write-Host '  4. Copy docker\.env.example -> docker\.env and start your local test DB (podman compose / docker compose)'
