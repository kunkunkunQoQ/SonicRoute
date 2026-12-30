<#
.SYNOPSIS
Run targeted verification checks by changed scope (avoids redundant full-suite runs).
#>
[CmdletBinding()]
param(
    [ValidateSet('Docs', 'Core', 'Audio', 'Android', 'Edition', 'Plugins', 'BenchmarkLab', 'All')]
    [string[]]$Scope = @('Docs'),
    [ValidateSet('Full', 'Lite')]
    [string]$Edition = 'Full',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'WorkspaceOutputs.ps1')
$outputsRoot = Resolve-WorkspaceOutputsRoot -StartPath $repo

$localDotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { (Get-Command dotnet).Source }

$expanded = if ($Scope -contains 'All') {
    @('Docs', 'Core', 'Audio', 'Android', 'Edition', 'Plugins', 'BenchmarkLab')
} else {
    @($Scope | Select-Object -Unique)
}

function Get-ScopedRunPath([string]$SlotName) {
    # Preview must not clear an existing run.
    if ($DryRun) { return Join-Path $outputsRoot "runs/active/$SlotName" }
    Resolve-ManagedRunDirectory -OutputsRoot $outputsRoot -SlotName $SlotName
}

function Invoke-Step {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = $repo
    )
    $cmdText = $FilePath + $(if ($Arguments.Count) { ' ' + ($Arguments -join ' ') } else { '' })
    if ($DryRun) {
        Write-Host "[DRY-RUN][$Name] (cwd=$WorkingDirectory) $cmdText"
        return
    }
    Write-Host "==> [$Name] $cmdText"
    Push-Location $WorkingDirectory
    try {
        & $FilePath @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "Scoped check '$Name' failed with exit code $LASTEXITCODE"
        }
    } finally {
        Pop-Location
    }
}

foreach ($s in $expanded) {
    switch ($s) {
        'Docs' {
            Invoke-Step -Name 'Docs/anonymize.test' -FilePath 'node' -Arguments @('--test', 'docs/performance/anonymize.test.cjs')
            Invoke-Step -Name 'Docs/performance' -FilePath 'node' -Arguments @('docs/performance/render.cjs', '--check')
            Invoke-Step -Name 'Docs/readme' -FilePath 'node' -Arguments @('docs/readme/generate.cjs', '--check')
        }
        'Core' {
            Invoke-Step -Name 'Core/SerializationChecks' -FilePath $dotnet -Arguments @('run', '--project', 'packaging/Tests/SerializationChecks/Checks.csproj', '-c', 'Release', '-f', 'net10.0-windows')
            $coreOut = Get-ScopedRunPath 'scoped-core'
            $priorData = $env:SONICROUTE_DATA_DIRECTORY
            try {
                $env:SONICROUTE_DATA_DIRECTORY = Join-Path $coreOut 'persistence'
                Invoke-Step -Name 'Core/PersistenceChecks' -FilePath $dotnet -Arguments @('run', '--project', 'packaging/Tests/PersistenceChecks/Checks.csproj', '-c', 'Release', '-f', 'net10.0-windows')
                # The compatibility harness checks its own executable path for this exact segment.
                $legacyOut = Join-Path $coreOut '中文 空格'
                $env:SONICROUTE_DATA_DIRECTORY = Join-Path $coreOut 'legacy-data'
                Invoke-Step -Name 'Core/LegacyCompatBuild' -FilePath $dotnet -Arguments @('build', 'packaging/Tests/LegacyCompatChecks/Checks.csproj', '-c', 'Release', '-o', $legacyOut)
                Invoke-Step -Name 'Core/LegacyCompatChecks' -FilePath (Join-Path $legacyOut 'LegacyCompatChecks.exe') -Arguments @('checks')
            } finally {
                $env:SONICROUTE_DATA_DIRECTORY = $priorData
            }
        }
        'Audio' {
            Invoke-Step -Name 'Audio/AudioPathChecks' -FilePath $dotnet -Arguments @('run', '--project', 'packaging/Tests/AudioPathChecks/Checks.csproj', '-c', 'Release', '-f', 'net10.0-windows')
            Invoke-Step -Name 'Audio/MonitoringChecks' -FilePath $dotnet -Arguments @('run', '--project', 'packaging/Tests/MonitoringChecks/Checks.csproj', '-c', 'Release', '-f', 'net10.0-windows')
            Invoke-Step -Name 'Audio/AudioIdentityChecks' -FilePath $dotnet -Arguments @('run', '--project', 'Native/ProductChecks/AudioIdentityChecks/AudioIdentityChecks.csproj', '-c', 'Release')
        }
        'Android' {
            $androidOut = Get-ScopedRunPath 'scoped-android'
            Invoke-Step -Name 'Android/srap-capture' -FilePath $dotnet -Arguments @('run', '--project', 'checks/AndroidAudioChecks/AndroidAudioChecks.csproj', '-c', 'Release', '--', '--srap-capture', (Join-Path $androidOut 'srap-capture'))
            Invoke-Step -Name 'Android/managed-connections' -FilePath $dotnet -Arguments @('run', '--project', 'checks/AndroidAudioChecks/AndroidAudioChecks.csproj', '-c', 'Release', '--', '--managed-connections', (Join-Path $androidOut 'managed-connections'))
            Invoke-Step -Name 'Android/cooperative-compat' -FilePath $dotnet -Arguments @('run', '--project', 'checks/AndroidAudioChecks/AndroidAudioChecks.csproj', '-c', 'Release', '--', '--cooperative-compat', (Join-Path $androidOut 'cooperative-compat'))
        }
        'Edition' {
            Invoke-Step -Name 'Edition/BuildContracts' -FilePath 'powershell' -Arguments @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'checks/EditionChecks/Check-BuildContracts.ps1', '-DotnetPath', $dotnet)
            $editionOut = Get-ScopedRunPath ("scoped-edition-$Edition".ToLowerInvariant())
            Invoke-Step -Name 'Edition/EditionChecks' -FilePath $dotnet -Arguments @('run', '--project', 'checks/EditionChecks/EditionChecks.csproj', '-c', 'Release', "-p:SonicRouteEdition=$Edition", '--', $editionOut)
            $relOut = Get-ScopedRunPath ("scoped-reliability-$Edition".ToLowerInvariant())
            Invoke-Step -Name 'Edition/ReliabilityChecks' -FilePath $dotnet -Arguments @('run', '--project', 'checks/ReliabilityChecks/ReliabilityChecks.csproj', '-c', 'Release', "-p:SonicRouteEdition=$Edition", '--', $relOut)
        }
        'Plugins' {
            Invoke-Step -Name "Plugins/$Edition" -FilePath 'powershell' -Arguments @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'checks/PluginChecks/Run.ps1', '-Edition', $Edition)
        }
        'BenchmarkLab' {
            Invoke-Step -Name 'BenchmarkLab/IsolatedChecks' -FilePath 'powershell' -Arguments @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'Invoke-IsolatedChecks.ps1', '-Mode', 'Light') -WorkingDirectory (Join-Path $repo 'tools\SonicRoute.BenchmarkLab')
        }
    }
}

Write-Host ("Scoped checks completed: " + ($expanded -join ', '))
