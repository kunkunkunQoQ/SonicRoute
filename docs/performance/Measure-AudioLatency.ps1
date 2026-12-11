[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BenchmarkLab,
    [Parameter(Mandatory)][string]$ReleaseRun,
    [Parameter(Mandatory)][string]$AssetDirectory,
    [Parameter(Mandatory)][string]$RunDirectory,
    [ValidateRange(6,1000)][int]$Pulses = 100,
    [ValidateRange(1,10)][int]$Rounds = 3,
    [string]$SourceEndpoint,
    [string[]]$SinkEndpoints,
    [switch]$SkipReferenceChain,
    [int]$TimeoutSeconds = 0,
    [ValidateRange(0,1000000)][int]$PublicRunOrder = 0
)

$ErrorActionPreference = 'Stop'
$null = Get-Command node -ErrorAction Stop
$BenchmarkLab = (Get-Item -LiteralPath $BenchmarkLab).FullName
$assets = (Get-Item -LiteralPath $AssetDirectory).FullName
$release = Get-Content -LiteralPath $ReleaseRun -Raw | ConvertFrom-Json
if (($release.schema -ne 1 -and $release.schema -ne 2) -or !$release.assets) {
    throw 'Supply a public resource run listing the verified release assets.'
}

$editionNames = @($release.assets.PSObject.Properties.Name)
if ($editionNames.Count -eq 0) { throw 'Release run contains no verified assets.' }

$directory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RunDirectory)
if (Test-Path -LiteralPath $directory) { throw 'Use a new latency run directory.' }
$null = New-Item -ItemType Directory -Path $directory

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
function Write-Utf8NoBom([string]$path, [string]$content) {
    [IO.File]::WriteAllText($path, $content, $utf8NoBom)
}

$perfMutex = New-Object System.Threading.Mutex($false, 'Local\SonicRoute.PerformanceMeasureLock')
$mutexAcquired = $false
try {
    try {
        $mutexAcquired = $perfMutex.WaitOne(0)
    } catch [System.Threading.AbandonedMutexException] {
        $mutexAcquired = $true
    }
    if (!$mutexAcquired) {
        throw 'Another SonicRoute performance measurement is already running. Run measurements strictly sequentially.'
    }

    # Verify all target executables upfront before running any round.
    $verifiedAssets = @{}
    foreach ($edition in $editionNames) {
        $asset = $release.assets.$edition
        $exe = Join-Path $assets $asset.name
        if (!(Test-Path -LiteralPath $exe)) { throw "Missing release asset: $exe" }
        $actualHash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $asset.sha256.ToLowerInvariant()) { throw "Release digest mismatch for $edition." }
        $verifiedAssets[$edition] = [ordered]@{ asset = $asset; exe = $exe }
    }

    $labDir = Split-Path -Parent $BenchmarkLab
    $labDll = Join-Path $labDir 'SonicRoute.BenchmarkLab.dll'
    $runnerExeHash = (Get-FileHash -LiteralPath $BenchmarkLab -Algorithm SHA256).Hash.ToLowerInvariant()
    $runnerDllHash = if (Test-Path -LiteralPath $labDll) {
        (Get-FileHash -LiteralPath $labDll -Algorithm SHA256).Hash.ToLowerInvariant()
    } else { $runnerExeHash }

    # Dynamic timeout: generously sized for pulse count, reference chain, negative controls, and settle time.
    $effectiveTimeout = if ($TimeoutSeconds -gt 0) {
        $TimeoutSeconds
    } else {
        [Math]::Max(240, [int]([Math]::Ceiling($Pulses * 3.5)) + 120)
    }

    # Track per-edition round descriptors (small metadata only; raw evidence JSONs are merged in Node.js to avoid PS 5.1 2MB/JavaScriptSerializer bugs).
    $perEditionSlots = @{}
    foreach ($edition in $editionNames) {
        $perEditionSlots[$edition] = @()
    }

    for ($round = 1; $round -le $Rounds; $round++) {
        $order = if ($round % 2 -eq 0 -and $editionNames.Count -gt 1) {
            $rev = @($editionNames)
            [Array]::Reverse($rev)
            $rev
        } else {
            @($editionNames)
        }

        foreach ($edition in $order) {
            $info = $verifiedAssets[$edition]
            $exe = $info.exe
            $asset = $info.asset
            $name = $edition.ToLowerInvariant()
            $tag = "r$round-$name"

            $parameters = @(
                '--target', $exe,
                '--profile', 'custom',
                '--suite', 'latency',
                '--scenario', 'audio_forwarding_latency',
                '--iterations', "$Pulses",
                '--timeout', "$effectiveTimeout"
            )
            if ($SourceEndpoint) { $parameters += @('--source-endpoint', $SourceEndpoint) }
            if ($SinkEndpoints -and $SinkEndpoints.Count -gt 0) {
                $parameters += @('--sink-endpoints', ($SinkEndpoints -join ','))
            }
            if ($SkipReferenceChain) { $parameters += '--skip-reference-chain' }

            Write-Host "$($release.release) [Round $round/$Rounds] $edition · Calibrated WASAPI chirp loopback ($Pulses pulses/phase)"
            $capOut = & $BenchmarkLab capabilities --target $exe --json
            $capExit = $LASTEXITCODE
            Write-Utf8NoBom (Join-Path $directory "$tag-capabilities.json") (($capOut | Out-String))
            if ($capExit -ne 0) {
                Write-Warning "BenchmarkLab capabilities returned exit code $capExit for $edition round $round."
            }

            $planOut = & $BenchmarkLab plan @parameters --json
            $planExit = $LASTEXITCODE
            Write-Utf8NoBom (Join-Path $directory "$tag-plan.json") (($planOut | Out-String))

            $case = Join-Path $directory $tag
            $runExit = $planExit
            if ($planExit -eq 0) {
                $runOut = & $BenchmarkLab run @parameters --output $case --json
                $runExit = $LASTEXITCODE
                Write-Utf8NoBom (Join-Path $directory "$tag-outcome.json") (($runOut | Out-String))
            }

            $reportFile = Join-Path $case 'run_evidence.json'
            $metadataFile = Join-Path $case 'run_metadata.json'
            $evHash = if (Test-Path -LiteralPath $reportFile) {
                (Get-FileHash -LiteralPath $reportFile -Algorithm SHA256).Hash.ToLowerInvariant()
            } else { $null }

            $perEditionSlots[$edition] += [PSCustomObject]@{
                round = $round
                editionOrder = @($order)
                planExit = $planExit
                runExit = $runExit
                reportFile = $reportFile
                metadataFile = $metadataFile
                rawEvidenceSha256 = $evHash
            }
        }
    }

    $assembleScript = @'
const fs = require('node:fs');
const { anonymize, verify } = require(process.argv[2]);
const spec = JSON.parse(fs.readFileSync(process.argv[3], 'utf8').replace(/^\uFEFF/, ''));

const trials = [];
const rawEvidenceSha256s = [];
const roundMetadata = [];
let host = null;
let protocol = null;
let runner = 'BenchmarkLab';
let startedUtc = null;
let finishedUtc = null;
let exitCode = 0;
let reason = null;

for (const slot of spec.slots) {
  if (slot.runExit !== 0 && exitCode === 0) exitCode = slot.runExit;
  if (fs.existsSync(slot.reportFile) && fs.existsSync(slot.metadataFile)) {
    const metadata = JSON.parse(fs.readFileSync(slot.metadataFile, 'utf8').replace(/^\uFEFF/, ''));
    const observations = JSON.parse(fs.readFileSync(slot.reportFile, 'utf8').replace(/^\uFEFF/, ''));
    const obsList = Array.isArray(observations) ? observations : [observations];
    if (!metadata.SourceFilesUnchanged || String(metadata.TargetFiles?.executable || '').toLowerCase() !== String(spec.asset.sha256).toLowerCase()) {
      throw new Error(`BenchmarkLab target verification failed for ${spec.edition} round ${slot.round}.`);
    }
    const ts = new Date(metadata.TimestampUtc).toISOString();
    if (!startedUtc) startedUtc = ts;
    finishedUtc = new Date().toISOString();
    runner = 'BenchmarkLab ' + metadata.ToolVersion;
    protocol = metadata.Protocol;
    const env = metadata.Environment || {};
    host = {
      OperatingSystem: env.OperatingSystem,
      OsVersion: env.OsVersion,
      OsArchitecture: env.OsArchitecture,
      LogicalProcessorCount: env.LogicalProcessorCount,
      TotalPhysicalMemoryMb: env.TotalPhysicalMemoryMb,
      DotNetRuntime: env.DotNetRuntime
    };
    rawEvidenceSha256s.push(slot.rawEvidenceSha256);
    roundMetadata.push({
      round: slot.round,
      editionOrder: slot.editionOrder,
      exitCode: slot.runExit,
      rawEvidenceSha256: slot.rawEvidenceSha256
    });
    for (const obs of obsList) {
      trials.push({
        Round: slot.round,
        EditionOrder: slot.editionOrder,
        StartedUtc: obs.StartedUtc,
        CompletedUtc: obs.CompletedUtc,
        ScenarioId: obs.ScenarioId,
        ExecutionState: obs.ExecutionState,
        ErrorMessage: obs.ErrorMessage,
        Latency: obs.Latency,
        Observations: obs.Observations,
        MissingCapabilities: obs.MissingCapabilities
      });
    }
  } else {
    reason = slot.planExit !== 0 ? 'BenchmarkLab could not plan this test.' : 'BenchmarkLab produced no latency evidence.';
    roundMetadata.push({
      round: slot.round,
      editionOrder: slot.editionOrder,
      exitCode: slot.runExit,
      rawEvidenceSha256: null
    });
  }
}

const published = {
  schema: 2,
  release: spec.release,
  releaseCommit: spec.releaseCommit,
  edition: spec.edition,
  asset: spec.asset,
  startedUtc: startedUtc || new Date().toISOString(),
  finishedUtc: finishedUtc || new Date().toISOString(),
  runner,
  runnerSha256: spec.runnerDllHash,
  runnerExeSha256: spec.runnerExeHash,
  rawEvidenceSha256: rawEvidenceSha256s[0] || null,
  rawEvidenceSha256s,
  exitCode,
  rounds: spec.rounds,
  alternatingEditionOrder: spec.alternatingEditionOrder,
  pulsesPerPhase: spec.pulsesPerPhase,
  protocol,
  host,
  roundMetadata,
  trials
};
if (reason) published.reason = reason;

fs.writeFileSync(spec.privatePath, JSON.stringify(published, null, 2) + '\n', 'utf8');
const anon = anonymize(published, spec.publicRunOrder);
verify(anon);
fs.writeFileSync(spec.publicTempPath, JSON.stringify(anon, null, 2) + '\n', 'utf8');
'@

    $anonymizePath = Join-Path $PSScriptRoot 'anonymize.cjs'
    foreach ($edition in $editionNames) {
        $name = $edition.ToLowerInvariant()
        $asset = $verifiedAssets[$edition].asset
        $private = Join-Path $directory "latency-$name.private.json"
        $json = Join-Path $directory "latency-$name.json"
        $temporary = "$json.tmp"
        $specPath = Join-Path $directory "assemble-$name.spec.json"

        $spec = [PSCustomObject]@{
            release = $release.release
            releaseCommit = $release.releaseCommit
            edition = $edition
            asset = [PSCustomObject]@{
                name = $asset.name
                bytes = $asset.bytes
                sha256 = $asset.sha256
                url = $asset.url
            }
            runnerDllHash = $runnerDllHash
            runnerExeHash = $runnerExeHash
            rounds = $Rounds
            alternatingEditionOrder = ($Rounds -gt 1 -and $editionNames.Count -gt 1)
            pulsesPerPhase = $Pulses
            publicRunOrder = $PublicRunOrder
            privatePath = $private
            publicTempPath = $temporary
            slots = @($perEditionSlots[$edition])
        }
        Write-Utf8NoBom $specPath ($spec | ConvertTo-Json -Depth 10)
        & node -e $assembleScript $anonymizePath $specPath
        if ($LASTEXITCODE -ne 0) { throw "Public latency assembly/anonymization failed for $edition." }
        Move-Item -LiteralPath $temporary -Destination $json -Force
        Remove-Item -LiteralPath $specPath -Force -ErrorAction SilentlyContinue
        Write-Host $json
        $PublicRunOrder++
    }
}
finally {
    if ($mutexAcquired) {
        try { $perfMutex.ReleaseMutex() } catch {}
    }
    $perfMutex.Dispose()
}
