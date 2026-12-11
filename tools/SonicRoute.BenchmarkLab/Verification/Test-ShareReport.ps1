[CmdletBinding()]
param([Parameter(Mandatory)][string]$Tool)
$ErrorActionPreference = 'Stop'
$Tool = (Resolve-Path -LiteralPath $Tool).ProviderPath
$root = Join-Path ([IO.Path]::GetTempPath()) ('BenchmarkLab-share-' + [guid]::NewGuid().ToString('N'))
$source = Join-Path $root 'private source'
$shared = Join-Path $root 'shared output'
$run = Join-Path $root 'historical run'
New-Item -ItemType Directory -Path $source, $run | Out-Null
$utf8 = [Text.UTF8Encoding]::new($false)
$env:SONICROUTE_BENCHMARK_BASELINES_DIR = Join-Path $root 'baselines'

function PutJson([string]$file, $body) {
    [IO.File]::WriteAllText($file,(ConvertTo-Json -InputObject $body -Depth 30),$utf8)
}
function Invoke-Json([int]$code,[string[]]$cli) {
    $out = & $Tool @cli
    if ($LASTEXITCODE -ne $code) { throw "Expected exit $code, got $LASTEXITCODE; $($out -join ' ')" }
    $out | ConvertFrom-Json
}
function Assert([bool]$ok,[string]$message) {
    if (!$ok) { throw $message }
    Write-Output "PASS $message"
}
$private = @(
    'USER_PRIVATE_XYZA', 'HOST_PRIVATE_XYZB', 'CPU_PRIVATE_XYZC', 'GPU_PRIVATE_XYZD',
    'DATE_PRIVATE_XYZE', 'UNC_PRIVATE_XYZF', 'POSIX_PRIVATE_XYZG', 'URI_PRIVATE_XYZH',
    'DEVICE_PRIVATE_XYZI', 'REVIEW_PRIVATE_XYZJ', 'ID_PRIVATE_XYZK', 'PATH_PRIVATE_XYZL',
    ('f' * 64)
)
$freeText = 'C:\Users\USER_PRIVATE_XYZA\PATH_PRIVATE_XYZL \\HOST_PRIVATE_XYZB\UNC_PRIVATE_XYZF /home/POSIX_PRIVATE_XYZG file:///C:/URI_PRIVATE_XYZH DEVICE_PRIVATE_XYZI </script>'
$hardware = @{
    MachineName = $private[1]; CpuModel = $private[2]; OperatingSystem = $private[3]
    OsVersion = '10.0.12345'; OsBuild = 12345; TotalPhysicalMemoryMb = 2048; OsArchitecture = 'X64'; LogicalProcessorCount = 12; ProcessArchitecture = 'X64'
}
$known = @{
    ScenarioId = 'tool_self_overhead'; ScenarioName = $private[4]; Category = 'Latency'; Module = 'Self'
    ExecutionState = 'EvidenceInsufficient'; Verdict = 'Inconclusive'; Notes = $freeText
    BaselineSummary = @{ SampleCount = 0; MeasurementValid = $false; MeasurementError = $private[4] }
    CandidateSummary = @{ SampleCount = 13; MeasurementValid = $true; TotalCpuTimeMs = 4.2; PrivateMemoryMeanMb = 12.43 }
    CandidateLatency = @{
        PrimaryMetricName = $private[8]; BottleneckSummary = $freeText
        Series = @(@{ Name = $private[8]; Stage = $freeText; Method = 'CrossDeviceEstimated'; ClockDomain = 'CrossDeviceClockSynced'; ClockUncertaintyMs = 1.25; ValidSampleCount = 10; P50 = 7.5 }, @{ Name = 'No data'; Method = 'Unmeasured'; ValidSampleCount = 0; P50 = 123 })
        Stages = @(@{ StageName = $freeText; Method = 'InProcessTimestamp'; MedianMs = 3.55 })
    }
    MetricComparisons = @(@{
        MetricName = 'Total CPU Time'; MetricGroup = 'Performance'; Unit = 'ms'; Verdict = 'Inconclusive'
        CandidateValue = 4.2; BaselineValue = 3; ThresholdPercent = 5; Details = $freeText
        RoundEvidence = @{ Method = 'paired-t'; BaselineCount = 2; CandidateCount = 2; DecisionLimit = 0.15 }
    })
}
$unsupported = @{
    ScenarioId = $private[10]; ScenarioName = $freeText; Category = $private[4]; Module = $private[3]
    ExecutionState = 'Unsupported'; Unsupported = $true; Verdict = 'Inconclusive'
}
$doc = @{
    Environment = $hardware; ReportHtmlPath = $freeText; CandidateTarget = $freeText; BaselineTarget = $freeText
    CandidateSha256 = $private[12]; Limitations = @($freeText); Profile = 'Light'; Categories = @('Latency', $private[4])
    BaselineSavedUtc = '2025-12-01T12:34:56Z'; OverallVerdict = 'Inconclusive'; Rounds = 2
    Scenarios = @($known,$unsupported); Runs = @()
}
$evidence = Join-Path $source 'report.json'
PutJson $evidence $doc
$local = Invoke-Json 0 @('report','summary',$source,'--json')
$evidenceHash = (Get-FileHash -LiteralPath $evidence).Hash
$reviewFile = Join-Path $source 'ai-review.json'
PutJson $reviewFile @{ Schema='BenchmarkLab.AIReview.v1'; ReportSha256=$local.ReportSha256; Status='complete'; Author=@{Kind='ai';Model=$private[9]}; Summary=$freeText; GeneratedUtc='2025-12-01T12:34:56Z' }
$reviewHash = (Get-FileHash -LiteralPath $reviewFile).Hash
$preview = Invoke-Json 0 @('report','share',$source,'--json')
Assert ($preview.Schema -eq 'BenchmarkLab.ShareReport.v1' -and $preview.SourceReportSha256 -eq $local.ReportSha256) 'Preview is identified as share-safe and uses the existing source digest'
Assert ((Get-ChildItem -LiteralPath $source -Force | Measure-Object).Count -eq 2) 'Preview has no written output in the source directory'
$receipt = Invoke-Json 0 @('report','share',$source,'--output',$shared,'--json')
$jsonPath = Join-Path $shared 'share-report.json'
Assert ($receipt.ShareJsonSha256 -eq (Get-FileHash -LiteralPath $jsonPath).Hash -and $receipt.ShareJsonSha256 -ne $local.ReportSha256) 'Share file hash is verified and distinct from the source digest'
Assert ((Get-ChildItem -LiteralPath $shared | Measure-Object).Count -eq 3) 'Only the three projected formats are written'
$json = [IO.File]::ReadAllText($jsonPath)
$md = [IO.File]::ReadAllText((Join-Path $shared 'share-report.md'))
$html = [IO.File]::ReadAllText((Join-Path $shared 'share-report.html'))
foreach ($marker in ($private + @('2025-12-01T12:34:56Z','ai-review.json','</script>'))) {
    Assert (!$json.Contains($marker) -and !$md.Contains($marker) -and !$html.Contains($marker)) "All three formats omit synthetic private marker $marker"
}
Assert ($md.Contains($json) -and $html.Contains([Net.WebUtility]::HtmlEncode($json))) 'Markdown and HTML derive from the same verified shared JSON'
Assert (!$html.Contains('<script') -and $html.Contains('<details>')) 'Share HTML is script-free with collapsed detail'
$dto = $json | ConvertFrom-Json
Assert ($dto.Scenarios[0].Core.CpuMs -match '4.20' -and $dto.Scenarios[0].Core.CpuMs -notmatch '0.00') 'Missing baseline CPU is not presented as zero'
Assert ($dto.Scenarios[0].CandidateLatency.Series[0].Method -eq 'CrossDeviceEstimated' -and $dto.Scenarios[0].CandidateLatency.Series[0].ClockUncertaintyMs -eq 1.25) 'Latency method and uncertainty survive redaction'
Assert ($null -eq $dto.Scenarios[0].CandidateLatency.Series[1].P50 -and $dto.Scenarios[0].CandidateLatency.Series[1].ValidSampleCount -eq 0) 'Unmeasured latency percentile is null, not an invented reading'
$plain = & $Tool report share $source
Assert ($LASTEXITCODE -eq 0 -and ($plain -join ' ') -notmatch 'Shared measurements' -and ($plain -join ' ') -match 'Primary P50') 'Terminal preview is concise; data detail is opt-in JSON or share files'
Assert ($dto.Status -eq 'INCONCLUSIVE' -and $dto.Scenarios[1].ExecutionState -eq 'Unsupported' -and $dto.Scenarios[0].ExecutionState -eq 'EvidenceInsufficient') 'Unsupported and insufficient evidence retain their actual state'
Assert ($dto.Scenarios[0].MetricComparisons[0].RoundEvidence.DecisionLimit -eq 0.15 -and $dto.Scenarios[0].MetricComparisons[0].ThresholdPercent -eq 5) 'Decision parameters remain intact'
$refused = Invoke-Json 2 @('report','share',$source,'--output',$shared,'--json')
Assert ($refused.ErrorType -eq 'ArgumentError' -and $receipt.ShareJsonSha256 -eq (Get-FileHash -LiteralPath $jsonPath).Hash) 'Existing export is not overwritten'
$refused = Invoke-Json 2 @('report','share',$source,'--output',$source,'--json')
$refused = Invoke-Json 2 @('report','share',$source,'--csv','--json')
Assert ($evidenceHash -eq (Get-FileHash -LiteralPath $evidence).Hash -and $reviewHash -eq (Get-FileHash -LiteralPath $reviewFile).Hash) 'Export cannot mix raw CSV or overwrite raw evidence and review'
$link = Join-Path $root 'linked share'
$realDir = Join-Path $root 'real share'
New-Item -ItemType Directory -Path $realDir | Out-Null
New-Item -ItemType Junction -Path $link -Target $realDir | Out-Null
$refused = Invoke-Json 2 @('report','share',$source,'--output',(Join-Path $link 'nested'),'--json')
Assert (!(Test-Path -LiteralPath (Join-Path $realDir 'nested'))) 'Junction ancestor destination rejected'
PutJson (Join-Path $run 'run_summary.json') @{ tool_self_overhead = @{ SampleCount=13; MeasurementValid=$true } }
PutJson (Join-Path $run 'run_evidence.json') @(@{ ScenarioId='tool_self_overhead'; ScenarioName=$freeText; ExecutionState='Completed'; Success=$true; Metrics=@{SampleCount=13;MeasurementValid=$true} })
$protocol = (Invoke-Json 0 @('plan','--profile','light','--scenario','tool_self_overhead','--json')).Protocol
$runMeta = @{ Profile='Light'; Tier='Quick'; Target=$Tool; TargetFiles=@{executable=('a'*64)}; SourceFilesUnchanged=$true
    PartialResult=$false; Rounds=1; Protocol=$protocol; SampleIntervalMs=$protocol.SampleIntervalMs }
$hardware.CapturedUtc = '2026-05-02T10:00:00Z'
$hardware.Calibration = @{ QpcFrequencyHz=10000000; QpcElapsedMs=256; TickCountElapsedMs=250
    PreciseWallElapsedMs=256; NominalSystemIncrementMs=15.625; DelayOvershootMs=@(0,0,1) }
$runMetaPath = Join-Path $run 'run_metadata.json'
PutJson $runMetaPath $runMeta
$r = Invoke-Json 2 @('baseline','save','historical-fixture','--from',$run,'--json')
Assert ($r.Error -match 'original measurement environment') 'Missing historical environment cannot be substituted with current host'
$runMeta.Environment = @{ MachineName = 'Only one field' }
PutJson $runMetaPath $runMeta
$r = Invoke-Json 2 @('baseline','save','historical-fixture','--from',$run,'--json')
Assert ($r.Error -match 'original measurement environment') 'Partial historical environment is rejected'
$runMeta.Environment = $hardware; $runMeta.TargetFiles = @{}
PutJson $runMetaPath $runMeta
$r = Invoke-Json 2 @('baseline','save','historical-fixture','--from',$run,'--json')
Assert ($r.Error -match 'historical executable SHA') 'Existing executable cannot supply missing historical hash'
$runMeta.TargetFiles.executable = 'a' * 64
PutJson $runMetaPath $runMeta
$runPreview = Invoke-Json 0 @('report','share',$run,'--json')
Assert ($runPreview.Kind -eq 'run' -and $runPreview.Scenarios[0].ExecutionState -eq 'Completed') 'Independent run sharing keeps observed execution state'
$stored = Invoke-Json 0 @('baseline','save','historical-fixture','--from',$run,'--json')
Assert ($stored.ExeSha256 -eq ('a' * 64) -and !$stored.Version) 'Valid history keeps original SHA and leaves version unknown despite an executable at the source path'
PutJson (Join-Path $run 'run_evidence.json') @()
$empty = Invoke-Json 0 @('report','share',$run,'--json')
Assert ($empty.Status -eq 'INCONCLUSIVE' -and $empty.Scenarios.Count -eq 0) 'Empty evidence is never reported as measured'
Write-Output "Evidence: $root"
