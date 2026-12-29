[CmdletBinding()]
param(
    [ValidateSet('Full','Lite')][string]$Edition = 'Full',
    [ValidateSet('x64','arm64')][string]$Architecture = 'x64',
    [string]$OutputRoot, [string]$VsRoot, [string]$ToolCache, [string]$Dotnet,
    [string]$PublishDirectory,
    [ValidateSet('Stable','Beta')][string]$Channel = 'Stable',
    [switch]$ExcludeHolidays,
    [switch]$IncludeHolidays
)
$ErrorActionPreference = 'Stop'
if ($IncludeHolidays -and $ExcludeHolidays) { throw 'Specify either -IncludeHolidays or -ExcludeHolidays.' }
$repository = Split-Path -Parent $PSScriptRoot
. (Join-Path $repository 'packaging\WorkspaceOutputs.ps1')
$outputsRoot = Resolve-WorkspaceOutputsRoot -StartPath $repository
Initialize-SharedDotnetCache -OutputsRoot $outputsRoot
if (!$OutputRoot) { $OutputRoot = Join-Path $outputsRoot "native-product-$($Channel.ToLowerInvariant())" }
$OutputRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
if (!$Dotnet) {
    $userSdk = Join-Path $env:LOCALAPPDATA 'Microsoft/dotnet/dotnet.exe'
    $Dotnet = if (Test-Path $userSdk) { $userSdk } else { (Get-Command dotnet).Source }
}
if (!$ToolCache) {
    $ToolCache = $env:SONICROUTE_NATIVE_TOOLCACHE
    $existingCache = Resolve-SharedToolchainDirectory -OutputsRoot $outputsRoot
    if (!$ToolCache -and (Test-Path -LiteralPath $existingCache -PathType Container)) { $ToolCache = $existingCache }
}
$holidays = if ($IncludeHolidays) { 'true' } else { 'false' }
$variant = "$Edition-$Architecture"
$build = Join-Path $OutputRoot "build/$variant"
$publish = if ($PublishDirectory) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PublishDirectory)
} else { Join-Path $OutputRoot "candidate/$variant" }
$log = Join-Path $build 'publish.log'
$null = New-Item -ItemType Directory -Path $publish,$build -Force
$previousPath, $previousLib, $previousIlcTools = $env:PATH, $env:LIB, $env:IlcUseEnvironmentalTools
Push-Location -LiteralPath $repository
try {
    . (Join-Path $PSScriptRoot 'Set-Phase1Toolchain.ps1') -Architecture $Architecture -VsRoot $VsRoot -ToolCache $ToolCache
    & $Dotnet publish Native/Product/Product.csproj -c Release -r "win-$Architecture" `
        "-p:SonicRouteEdition=$Edition" "-p:SonicRouteReleaseChannel=$Channel" "-p:SonicRouteIncludeHolidays=$holidays" "-p:ArtifactsPath=$build" -p:IlcUseEnvironmentalTools=true -o $publish *> $log
    if ($LASTEXITCODE) { Get-Content $log -Tail 20 | Write-Host; throw "Publish failed ($LASTEXITCODE). See $log." }
    if (Select-String -LiteralPath $log -Pattern '\bIL[23]\d{3}\s*:' -Quiet) {
        throw "Review AOT or trimming diagnostics in $log."
    }
    # Successful publish logs stay on the runner. Surface non-IL warnings for CI review too.
    if ($env:GITHUB_ACTIONS -eq 'true') {
        if (Test-Path -LiteralPath (Join-Path $publish 'WinRT.Runtime.dll')) {
            throw "Native AOT must link the WinRT runtime into the executable."
        }
        $warnings = @(Select-String -LiteralPath $log -Pattern '\bwarning\b')
        $warnings | ForEach-Object { Write-Host $_.Line }
        Write-Host "$variant publish warnings: $($warnings.Count)"
    }
    Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $publish 'SonicRoute.exe')
}
finally {
    $env:PATH, $env:LIB, $env:IlcUseEnvironmentalTools = $previousPath, $previousLib, $previousIlcTools
    Pop-Location
}
