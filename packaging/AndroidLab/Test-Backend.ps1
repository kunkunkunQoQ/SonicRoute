param([ValidateSet('modules','catalog','catalog-retained','connection-state','live','media')][string]$Mode = 'modules',[int]$Seconds = 120)
$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
. (Join-Path $repositoryRoot 'packaging\WorkspaceOutputs.ps1')
$outputsRoot = Resolve-WorkspaceOutputsRoot -StartPath $repositoryRoot
Initialize-SharedDotnetCache -OutputsRoot $outputsRoot
. (Join-Path $PSScriptRoot '../Updates/ReleaseLayout.ps1')
$dotnetExe = Resolve-ReleaseDotnet
$project = Join-Path $repositoryRoot 'checks\AndroidAudioChecks\AndroidAudioChecks.csproj'
$log = Get-RotatedLogPath -OutputsRoot $outputsRoot -Category 'android-backend' -Prefix ("backend-$Mode")
$testArgs = @()
if ($Mode -ne 'modules') {
    $jsonOut = Get-RotatedLogPath -OutputsRoot $outputsRoot -Category 'android-backend' -Prefix $Mode -Extension '.json'
    $testArgs = @(('--' + $Mode),(Join-Path $repositoryRoot 'AndroidRuntime'),$jsonOut)
}
if ($Mode -eq 'live') { $testArgs += @('cn.wenyu.bodian',"$Seconds") }
& $dotnetExe run --project $project -c Debug -p:UseSharedCompilation=false -- @testArgs *> $log
$testExit = $LASTEXITCODE
Get-Content -LiteralPath $log -Tail 28
Write-Output ('Test log: ' + $log)
if ($testExit -ne 0) { throw 'Backend checks failed' }
