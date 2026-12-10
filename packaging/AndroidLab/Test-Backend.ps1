param([ValidateSet('modules','catalog','catalog-retained','connection-state','live','media')][string]$Mode = 'modules',[int]$Seconds = 120)
$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$labRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$env:DOTNET_CLI_HOME = Join-Path $labRoot 'outputs\dotnet-home'
$env:NUGET_PACKAGES = Join-Path $labRoot 'outputs\nuget-packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
. (Join-Path $PSScriptRoot '../Updates/ReleaseLayout.ps1')
$dotnetExe = Resolve-ReleaseDotnet
$project = Join-Path $repositoryRoot 'checks\AndroidAudioChecks\AndroidAudioChecks.csproj'
$log = Join-Path $labRoot ('outputs\backend-' + $Mode + '-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')
$testArgs = @()
if ($Mode -ne 'modules') { $testArgs = @(('--' + $Mode),(Join-Path $repositoryRoot 'AndroidRuntime'),(Join-Path $labRoot ('outputs\' + $Mode + '-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.json'))) }
if ($Mode -eq 'live') { $testArgs += @('cn.wenyu.bodian',"$Seconds") }
& $dotnetExe run --project $project -c Debug -p:UseSharedCompilation=false -- @testArgs *> $log
$testExit = $LASTEXITCODE
Get-Content -LiteralPath $log -Tail 28
Write-Output ('Test log: ' + $log)
if ($testExit -ne 0) { throw 'Backend checks failed' }
