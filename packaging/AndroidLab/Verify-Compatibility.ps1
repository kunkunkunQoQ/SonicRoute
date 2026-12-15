$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
. (Join-Path $repositoryRoot 'packaging\WorkspaceOutputs.ps1')
$outputsRoot = Resolve-WorkspaceOutputsRoot -StartPath $repositoryRoot
Initialize-SharedDotnetCache -OutputsRoot $outputsRoot
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
. (Join-Path $PSScriptRoot '../Updates/ReleaseLayout.ps1')
$dotnetExe = Resolve-ReleaseDotnet
foreach ($target in @(
    @{ Name='legacy'; Project='SonicRoute.Legacy\SonicRoute.Legacy.csproj'; Framework='net48' }
)) {
    $log = Get-RotatedLogPath -OutputsRoot $outputsRoot -Category 'compat' -Prefix ("compat-$($target.Name)")
    & $dotnetExe build (Join-Path $repositoryRoot $target.Project) -c Debug -f $target.Framework -p:UseSharedCompilation=false ('-p:ArtifactsPivots=compat_' + $target.Name + '_x64') *> $log
    $buildExit = $LASTEXITCODE
    Get-Content -LiteralPath $log -Tail 5
    if ($buildExit -ne 0) { throw ('Compatibility build failed: ' + $target.Name) }
}
$rowLog = Get-RotatedLogPath -OutputsRoot $outputsRoot -Category 'compat' -Prefix 'native-app-row-names'
$rowUiDir = Resolve-ManagedRunDirectory -OutputsRoot $outputsRoot -SlotName 'native-row-ui'
& $dotnetExe run --project (Join-Path $repositoryRoot 'packaging\Tests\PanelChecks\Checks.csproj') -c Debug -p:UseSharedCompilation=false -- --app-row-names $rowUiDir *> $rowLog
$testExit = $LASTEXITCODE
Get-Content -LiteralPath $rowLog -Tail 10
if ($testExit -ne 0) { throw 'Existing Windows app-row check failed' }
