<#
.SYNOPSIS
    Regenerates the Kiota C# client from Tabularasa.Api's OpenAPI document, or verifies it is up to date.
.DESCRIPTION
    Builds Tabularasa.Api so the OpenAPI document is fresh, then runs `dotnet kiota generate` using the
    exact options stored in src/Tabularasa.Client/Generated/kiota-lock.json.
    With -Check, writes only to a temporary folder, leaves the working tree untouched, and exits with 1
    when openapi/tabularasa.json or src/Tabularasa.Client/Generated does not match the current API.
    Compatible with both Windows PowerShell 5.1 and PowerShell 7+ (pwsh).
#>
[CmdletBinding()]
param(
    [switch]$Check
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-JsonProperty {
    param(
        [Parameter(Mandatory)]$Object,
        [Parameter(Mandatory)][string]$Name,
        $Default = $null
    )

    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) {
        return $Default
    }

    return $property.Value
}

function Get-StringArrayProperty {
    param(
        [Parameter(Mandatory)]$Object,
        [Parameter(Mandatory)][string]$Name
    )

    $value = Get-JsonProperty -Object $Object -Name $Name -Default $null
    if ($null -eq $value) {
        return ,@()
    }

    return ,@($value | ForEach-Object { [string]$_ })
}

function Invoke-Native {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments
    )

    $prevEap = $ErrorActionPreference
    try {
        # Windows PowerShell 5.1 turns native stderr lines into terminating errors when EAP is Stop.
        # Out-Host keeps child stdout out of the function return pipeline so only $LASTEXITCODE returns.
        $ErrorActionPreference = 'Continue'
        & $FilePath @Arguments | Out-Host
        return $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }
}

function Ensure-KiotaTool {
    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $null = & dotnet kiota --version 2>&1
        if ($LASTEXITCODE -eq 0) {
            return
        }
    } finally {
        $ErrorActionPreference = $prevEap
    }

    $restoreExit = Invoke-Native -FilePath 'dotnet' -Arguments @('tool', 'restore')
    if ($restoreExit -ne 0) {
        throw "dotnet tool restore failed (exit $restoreExit)."
    }
}

function Get-KiotaGenerateArguments {
    param(
        [Parameter(Mandatory)]$Lock,
        [Parameter(Mandatory)][string]$OpenApiPath,
        [Parameter(Mandatory)][string]$OutputDir
    )

    $argsList = New-Object 'System.Collections.Generic.List[string]'
    $argsList.Add('kiota')
    $argsList.Add('generate')
    $argsList.Add('--openapi')
    $argsList.Add($OpenApiPath)
    $argsList.Add('--output')
    $argsList.Add($OutputDir)
    $argsList.Add('--language')
    $argsList.Add([string](Get-JsonProperty -Object $Lock -Name 'language' -Default 'CSharp'))
    $argsList.Add('--class-name')
    $argsList.Add([string](Get-JsonProperty -Object $Lock -Name 'clientClassName' -Default 'TabularasaClient'))
    $argsList.Add('--namespace-name')
    $argsList.Add([string](Get-JsonProperty -Object $Lock -Name 'clientNamespaceName' -Default 'Tabularasa.Client'))
    $argsList.Add('--type-access-modifier')
    $argsList.Add([string](Get-JsonProperty -Object $Lock -Name 'typeAccessModifier' -Default 'Public'))
    $argsList.Add('--clean-output')

    if ([bool](Get-JsonProperty -Object $Lock -Name 'usesBackingStore' -Default $false)) {
        $argsList.Add('--backing-store')
    }
    if ([bool](Get-JsonProperty -Object $Lock -Name 'excludeBackwardCompatible' -Default $false)) {
        $argsList.Add('--exclude-backward-compatible')
    }
    if ([bool](Get-JsonProperty -Object $Lock -Name 'includeAdditionalData' -Default $true)) {
        $argsList.Add('--additional-data')
    } else {
        $argsList.Add('--additional-data')
        $argsList.Add('false')
    }
    if ([bool](Get-JsonProperty -Object $Lock -Name 'disableSSLValidation' -Default $false)) {
        $argsList.Add('--disable-ssl-validation')
    }

    $serializers = Get-StringArrayProperty -Object $Lock -Name 'serializers'
    if ($serializers.Count -eq 0) {
        $argsList.Add('--serializer')
        $argsList.Add('none')
    } else {
        foreach ($serializer in $serializers) {
            $argsList.Add('--serializer')
            $argsList.Add($serializer)
        }
    }

    $deserializers = Get-StringArrayProperty -Object $Lock -Name 'deserializers'
    if ($deserializers.Count -eq 0) {
        $argsList.Add('--deserializer')
        $argsList.Add('none')
    } else {
        foreach ($deserializer in $deserializers) {
            $argsList.Add('--deserializer')
            $argsList.Add($deserializer)
        }
    }

    foreach ($mimeType in (Get-StringArrayProperty -Object $Lock -Name 'structuredMimeTypes')) {
        $argsList.Add('--structured-mime-types')
        $argsList.Add($mimeType)
    }
    foreach ($pattern in (Get-StringArrayProperty -Object $Lock -Name 'includePatterns')) {
        $argsList.Add('--include-path')
        $argsList.Add($pattern)
    }
    foreach ($pattern in (Get-StringArrayProperty -Object $Lock -Name 'excludePatterns')) {
        $argsList.Add('--exclude-path')
        $argsList.Add($pattern)
    }
    foreach ($rule in (Get-StringArrayProperty -Object $Lock -Name 'disabledValidationRules')) {
        $argsList.Add('--disable-validation-rules')
        $argsList.Add($rule)
    }
    foreach ($origin in (Get-StringArrayProperty -Object $Lock -Name 'allowedExternalOrigins')) {
        $argsList.Add('--allowed-external-origins')
        $argsList.Add($origin)
    }

    return $argsList.ToArray()
}

function Read-NormalizedText {
    param([Parameter(Mandatory)][string]$Path)
    $text = [System.IO.File]::ReadAllText($Path, [System.Text.UTF8Encoding]::new($false))
    return $text.Replace("`r`n", "`n").Replace("`r", "`n")
}

function Get-RelativeFileMap {
    param([Parameter(Mandatory)][string]$RootDir)

    $fullRoot = [System.IO.Path]::GetFullPath($RootDir).TrimEnd('\', '/')
    $map = @{}
    if (-not (Test-Path -LiteralPath $fullRoot)) {
        return $map
    }

    $files = @(Get-ChildItem -LiteralPath $fullRoot -Recurse -File)
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($fullRoot.Length + 1).Replace('\', '/')
        if ($relative -eq '.kiota.log' -or $relative -eq 'kiota-lock.json') {
            continue
        }
        $map[$relative] = $file.FullName
    }

    return $map
}

function Compare-GeneratedDirectories {
    param(
        [Parameter(Mandatory)][string]$CheckedInDir,
        [Parameter(Mandatory)][string]$FreshDir
    )

    $drift = New-Object 'System.Collections.Generic.List[string]'

    $checkedInFiles = Get-RelativeFileMap -RootDir $CheckedInDir
    $freshFiles = Get-RelativeFileMap -RootDir $FreshDir

    foreach ($rel in ($freshFiles.Keys | Sort-Object)) {
        if (-not $checkedInFiles.ContainsKey($rel)) {
            $drift.Add("missing in checked-in client: $rel")
            continue
        }
        $expected = Read-NormalizedText -Path $freshFiles[$rel]
        $actual = Read-NormalizedText -Path $checkedInFiles[$rel]
        if ($expected -cne $actual) {
            $drift.Add("differs in checked-in client: $rel")
        }
    }

    foreach ($rel in ($checkedInFiles.Keys | Sort-Object)) {
        if (-not $freshFiles.ContainsKey($rel)) {
            $drift.Add("stale extra file in checked-in client: $rel")
        }
    }

    $checkedInLockPath = Join-Path $CheckedInDir 'kiota-lock.json'
    $freshLockPath = Join-Path $FreshDir 'kiota-lock.json'
    if (-not (Test-Path -LiteralPath $checkedInLockPath)) {
        $drift.Add('missing in checked-in client: kiota-lock.json')
    } else {
        $checkedInLock = Get-Content -LiteralPath $checkedInLockPath -Raw | ConvertFrom-Json
        $freshLock = Get-Content -LiteralPath $freshLockPath -Raw | ConvertFrom-Json
        foreach ($field in @('descriptionHash', 'kiotaVersion', 'clientClassName', 'clientNamespaceName', 'typeAccessModifier', 'language', 'usesBackingStore', 'excludeBackwardCompatible', 'includeAdditionalData')) {
            $a = [string](Get-JsonProperty -Object $checkedInLock -Name $field -Default '')
            $b = [string](Get-JsonProperty -Object $freshLock -Name $field -Default '')
            if ($a -cne $b) {
                $drift.Add("kiota-lock.json differs on '$field' (checked-in='$a', generated='$b')")
            }
        }
    }

    return $drift.ToArray()
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$apiProject = [System.IO.Path]::Combine($repoRoot, 'src', 'Tabularasa.Api', 'Tabularasa.Api.csproj')
$openApiFile = [System.IO.Path]::Combine($repoRoot, 'openapi', 'tabularasa.json')
$generatedDir = [System.IO.Path]::Combine($repoRoot, 'src', 'Tabularasa.Client', 'Generated')
$lockFile = Join-Path $generatedDir 'kiota-lock.json'

if (-not (Test-Path -LiteralPath $lockFile)) {
    throw "Kiota lock file not found at $lockFile."
}

$lock = Get-Content -LiteralPath $lockFile -Raw | ConvertFrom-Json

Push-Location $repoRoot
try {
    Ensure-KiotaTool

    if (-not $Check) {
        $buildExit = Invoke-Native -FilePath 'dotnet' -Arguments @(
            'build', $apiProject, '--nologo', '--no-incremental', '-v', 'minimal'
        )
        if ($buildExit -ne 0) {
            throw "Building Tabularasa.Api failed (exit $buildExit)."
        }

        $kiotaArgs = Get-KiotaGenerateArguments `
            -Lock $lock `
            -OpenApiPath ([System.IO.Path]::Combine('openapi', 'tabularasa.json')) `
            -OutputDir ([System.IO.Path]::Combine('src', 'Tabularasa.Client', 'Generated'))

        $kiotaExit = Invoke-Native -FilePath 'dotnet' -Arguments $kiotaArgs
        if ($kiotaExit -ne 0) {
            throw "dotnet kiota generate failed (exit $kiotaExit)."
        }

        Write-Host '[ok] Updated openapi/tabularasa.json and src/Tabularasa.Client/Generated.'
        exit 0
    }

    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('tabularasa-client-check-' + [Guid]::NewGuid().ToString('N'))
    $tempOpenApiDir = Join-Path $tempRoot 'openapi'
    $tempClientDir = Join-Path $tempRoot 'generated'
    $null = New-Item -ItemType Directory -Path $tempOpenApiDir -Force
    $null = New-Item -ItemType Directory -Path $tempClientDir -Force

    try {
        # Write the fresh OpenAPI file into a temp folder so -Check never dirties the working tree.
        # --no-incremental ensures GenerateOpenApiDocuments runs even when Tabularasa.Api is already built.
        $buildExit = Invoke-Native -FilePath 'dotnet' -Arguments @(
            'build', $apiProject, '--nologo', '--no-incremental', '-v', 'quiet',
            "-p:OpenApiDocumentsDirectory=$tempOpenApiDir"
        )
        if ($buildExit -ne 0) {
            throw "Building Tabularasa.Api failed (exit $buildExit)."
        }

        $freshOpenApiFile = Join-Path $tempOpenApiDir 'tabularasa.json'
        $drift = New-Object 'System.Collections.Generic.List[string]'

        if (-not (Test-Path -LiteralPath $openApiFile)) {
            $drift.Add('missing checked-in OpenAPI document: openapi/tabularasa.json')
        } elseif ((Read-NormalizedText -Path $openApiFile) -cne (Read-NormalizedText -Path $freshOpenApiFile)) {
            $drift.Add('openapi/tabularasa.json does not match Tabularasa.Api build output')
        }

        $kiotaArgs = Get-KiotaGenerateArguments -Lock $lock -OpenApiPath $freshOpenApiFile -OutputDir $tempClientDir
        $kiotaExit = Invoke-Native -FilePath 'dotnet' -Arguments $kiotaArgs
        if ($kiotaExit -ne 0) {
            throw "dotnet kiota generate failed (exit $kiotaExit)."
        }

        foreach ($item in @(Compare-GeneratedDirectories -CheckedInDir $generatedDir -FreshDir $tempClientDir)) {
            $drift.Add($item)
        }

        if ($drift.Count -gt 0) {
            Write-Host '[drift] Generated client is out of sync with Tabularasa.Api:'
            foreach ($item in $drift) {
                Write-Host "  - $item"
            }
            Write-Host 'Run ./scripts/update-client.ps1 to regenerate.'
            exit 1
        }

        Write-Host '[ok] Checked-in OpenAPI document and Kiota client match Tabularasa.Api.'
        exit 0
    } finally {
        if (Test-Path -LiteralPath $tempRoot) {
            Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
} finally {
    Pop-Location
}
