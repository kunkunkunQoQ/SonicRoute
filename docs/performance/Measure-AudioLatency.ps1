#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BenchmarkLab,
    [Parameter(Mandatory)][string]$ReleaseRun,
    [Parameter(Mandatory)][string]$AssetDirectory,
    [Parameter(Mandatory)][string]$RunDirectory,
    [ValidateRange(6,60)][int]$Pulses = 20,
    [ValidateRange(0,1000000)][int]$PublicRunOrder = 0
)

$ErrorActionPreference = 'Stop'
$null = Get-Command node -ErrorAction Stop
$PSNativeCommandUseErrorActionPreference = $false
$BenchmarkLab = (Get-Item -LiteralPath $BenchmarkLab).FullName
$assets = (Get-Item -LiteralPath $AssetDirectory).FullName
$release = Get-Content -LiteralPath $ReleaseRun -Raw | ConvertFrom-Json -AsHashtable
if ($release.schema -ne 1 -or !$release.assets.Count) { throw 'Supply a public resource run listing the verified release assets.' }
$directory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RunDirectory)
if (Test-Path -LiteralPath $directory) { throw 'Use a new latency run directory.' }
$null = New-Item -ItemType Directory -Path $directory

foreach ($edition in $release.assets.Keys) {
    $asset = $release.assets[$edition]
    $exe = Join-Path $assets $asset.name
    if ((Get-FileHash -LiteralPath $exe).Hash -ne $asset.sha256) { throw "Release digest mismatch for $edition." }
    $name = $edition.ToLowerInvariant()
    $parameters = @('--target', $exe, '--profile', 'custom', '--suite', 'latency',
        '--scenario', 'audio_forwarding_latency', '--iterations', "$Pulses", '--timeout', '120')
    Write-Host "$($release.release) $edition · WASAPI loopback"
    & $BenchmarkLab capabilities --target $exe --json | Set-Content -LiteralPath (Join-Path $directory "$name-capabilities.json") -Encoding utf8NoBOM
    & $BenchmarkLab plan @parameters --json | Set-Content -LiteralPath (Join-Path $directory "$name-plan.json") -Encoding utf8NoBOM
    $planExit = $LASTEXITCODE
    $case = Join-Path $directory $name
    if ($planExit -eq 0) {
        & $BenchmarkLab run @parameters --output $case --json |
            Set-Content -LiteralPath (Join-Path $directory "$name-outcome.json") -Encoding utf8NoBOM
    }
    $exitCode = $LASTEXITCODE
    $reportFile = Join-Path $case 'run_evidence.json'
    $metadataFile = Join-Path $case 'run_metadata.json'
    if ((Test-Path -LiteralPath $reportFile) -and (Test-Path -LiteralPath $metadataFile)) {
        $metadata = Get-Content -LiteralPath $metadataFile -Raw | ConvertFrom-Json -AsHashtable
        $observations = @(Get-Content -LiteralPath $reportFile -Raw | ConvertFrom-Json -AsHashtable)
        if (!$metadata.SourceFilesUnchanged -or $metadata.TargetFiles.executable -ne $asset.sha256) {
            throw "BenchmarkLab target verification failed for $edition."
        }
        $started = ([DateTime]$metadata.TimestampUtc).ToUniversalTime().ToString('o')
        $published = [ordered]@{ schema=1; release=$release.release; releaseCommit=$release.releaseCommit
            edition=$edition; asset=$asset; startedUtc=$started; runner='BenchmarkLab ' + $metadata.ToolVersion
            runnerSha256=(Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $BenchmarkLab) 'SonicRoute.BenchmarkLab.dll')).Hash.ToLowerInvariant()
            rawEvidenceSha256=(Get-FileHash -LiteralPath $reportFile).Hash.ToLowerInvariant()
            exitCode=$exitCode; pulsesPerPhase=$Pulses; protocol=$metadata.Protocol
            host=$metadata.Environment | Select-Object OperatingSystem,OsVersion,OsArchitecture,LogicalProcessorCount,TotalPhysicalMemoryMb,DotNetRuntime
            trials=@($observations | Select-Object StartedUtc,CompletedUtc,ScenarioId,ExecutionState,ErrorMessage,Latency,Observations,MissingCapabilities) }
    }
    else {
        $published = [ordered]@{ schema=1; release=$release.release; releaseCommit=$release.releaseCommit
            edition=$edition; asset=$asset; startedUtc=[DateTime]::UtcNow.ToString('o'); runner='BenchmarkLab'
            exitCode=$exitCode; pulsesPerPhase=$Pulses; trials=@()
            reason=if ($planExit -ne 0) { 'BenchmarkLab could not plan this test.' } else { 'BenchmarkLab produced no latency evidence.' } }
    }
    $private = Join-Path $directory "latency-$name.private.json"
    $json = Join-Path $directory "latency-$name.json"
    $temporary = "$json.tmp"
    $published | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $private -Encoding utf8NoBOM
    & node (Join-Path $PSScriptRoot 'anonymize.cjs') $private $temporary $PublicRunOrder
    if ($LASTEXITCODE -ne 0) { throw 'Public latency anonymization failed.' }
    Move-Item -LiteralPath $temporary -Destination $json -Force
    $PublicRunOrder++
}
