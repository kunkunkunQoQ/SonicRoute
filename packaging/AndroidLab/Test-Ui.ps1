param([switch]$LiveDrop, [switch]$LiveMulti, [switch]$Lifecycle, [ValidateRange(1,600)][int]$Seconds = 120)
$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
. (Join-Path $repositoryRoot 'packaging\WorkspaceOutputs.ps1')
. (Join-Path $PSScriptRoot '../Updates/ReleaseLayout.ps1')
$dotnetExe = Resolve-ReleaseDotnet
$outputsRoot = Resolve-WorkspaceOutputsRoot -StartPath $repositoryRoot
Initialize-SharedDotnetCache -OutputsRoot $outputsRoot
$project = Join-Path $repositoryRoot 'checks\AndroidUiChecks\AndroidUiChecks.csproj'
$log = Get-RotatedLogPath -OutputsRoot $outputsRoot -Category 'android-ui' -Prefix 'ui'
$uiOutput = Resolve-ManagedRunDirectory -OutputsRoot $outputsRoot -SlotName 'android-ui'
New-Item -ItemType Directory -Path $uiOutput -Force | Out-Null
$catalogFixture = Join-Path $outputsRoot 'runs\fixtures\catalog.json'
if (!(Test-Path -LiteralPath $catalogFixture)) { $catalogFixture = Join-Path $outputsRoot 'catalog.json' }
$testArgs = @($uiOutput, $catalogFixture)
$mediaDir = Join-Path $outputsRoot 'runs\logs\android-backend'
$mediaPreview = if (Test-Path -LiteralPath $mediaDir) {
    Get-ChildItem -LiteralPath $mediaDir -Filter 'media-*.json' -File | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
} else { $null }
if (-not $mediaPreview) {
    $mediaPreview = Get-ChildItem -LiteralPath $outputsRoot -Filter 'media-*.json' -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
}
if ($mediaPreview) { $testArgs += @('--media-preview', $mediaPreview.FullName) }
if ($LiveDrop) { $testArgs += @('--live-drop','--seconds',$Seconds.ToString()) }
if ($LiveMulti) { $testArgs += @('--live-multi','--seconds',$Seconds.ToString()) }
if ($Lifecycle) { $testArgs += '--lifecycle' }
& $dotnetExe run --project $project -c Debug -p:UseSharedCompilation=false -- @testArgs *> $log
$testExit = $LASTEXITCODE
Get-Content -LiteralPath $log -Tail 26
Write-Output ('UI log: ' + $log)
if ($testExit -ne 0) { throw 'UI checks failed' }
