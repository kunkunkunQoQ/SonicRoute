[CmdletBinding()]
param([string]$OutputDirectory,[string]$DotnetPath,[string]$VsRoot,[string]$ToolCache,
      [ValidateSet('Stable','Beta')][string]$Channel='Stable',[switch]$Reuse,[switch]$KeepHistory)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/ReleaseLayout.ps1"
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
. (Join-Path $root 'packaging\WorkspaceOutputs.ps1')
$outputsRoot=Resolve-WorkspaceOutputsRoot -StartPath $root
Initialize-SharedDotnetCache -OutputsRoot $outputsRoot
$output=Resolve-ManagedRunDirectory -OutputsRoot $outputsRoot -SlotName ("release-candidate-$($Channel.ToLowerInvariant())") -ExplicitDirectory $OutputDirectory -Reuse:$Reuse -KeepHistory:$KeepHistory -AlreadyExistsMessage 'Use a fresh output directory; existing builds are never deleted or overwritten.'
$version=([xml](Get-Content -LiteralPath "$root/build/Version.props" -Raw)).Project.PropertyGroup.SonicRouteVersion
$matrix=@(Get-ReleaseMatrix $version $Channel)
$dotnet=Resolve-ReleaseDotnet $DotnetPath
$before=Get-ReleaseSourceState $root
$priorDotnetRoot=$env:DOTNET_ROOT
# SDK selection searches from the working directory, not the project argument.
# Honor this repository's global.json even when invoked by an absolute path.
Push-Location -LiteralPath $root
try {
    $env:DOTNET_ROOT=Split-Path -Parent $dotnet
    $includePlugins = if ($Channel -eq 'Beta') { 'true' } else { 'false' }
    if ($Channel -eq 'Stable') {
        foreach ($edition in 'Full','Lite') {
            $contractJson = & $dotnet msbuild "$root/Native/Product/Product.csproj" -nologo -p:Configuration=Release `
                "-p:SonicRouteEdition=$edition" -p:SonicRouteReleaseChannel=Stable -p:SonicRouteIncludePlugins=false `
                -getProperty:SonicRouteIncludePlugins,DefineConstants -getItem:Compile
            if ($LASTEXITCODE -ne 0) { throw "Stable release plugin-exclusion contract check failed for $edition." }
            $contract = ($contractJson -join "`n") | ConvertFrom-Json
            if ($contract.Properties.SonicRouteIncludePlugins -ne 'false' -or
                ($contract.Properties.DefineConstants -split ';') -contains 'SONICROUTE_PLUGINS' -or
                ($contract.Items.Compile.FullPath -match '\\Plugins\\|\\PluginsPageView|\\MainWindowShell\.Plugins\.cs$')) {
                throw "Stable release ($edition) must exclude the plugin system."
            }
        }
    }
    $assets=Join-Path $output 'assets';New-Item -ItemType Directory -Path $assets -Force|Out-Null
    & $dotnet build "$root/SonicRoute.Native.slnx" -c Release "-p:SonicRouteReleaseChannel=$Channel" "-p:SonicRouteIncludePlugins=$includePlugins" "-p:ArtifactsPath=$output/solution" --nologo
    if($LASTEXITCODE -ne 0){throw 'Solution Release build failed.'}
    foreach($variant in $matrix){
        if($variant.Edition -notin @('Full','Lite')){throw 'Use the historical source tag to build pre-2.0 releases.'}
        $destination=Join-Path $output "$($variant.Edition.ToLowerInvariant())-$($variant.Framework)-$($variant.Architecture)"
        Write-Host "Publishing $($variant.Asset) ($($variant.Framework), win-$($variant.Architecture))..."
        & "$root/Native/Build-Product.ps1" -Edition $variant.Edition -Architecture $variant.Architecture `
            -OutputRoot $output -PublishDirectory $destination -Dotnet $dotnet -VsRoot $VsRoot -ToolCache $ToolCache -Channel $Channel `
            -IncludePlugins:($includePlugins -eq 'true') -ExcludePlugins:($includePlugins -ne 'true') | Out-Null
        $buildPath=Join-Path $output "build/$($variant.Edition)-$($variant.Architecture)"
        $restore=Get-Content -LiteralPath (Join-Path $buildPath 'obj/Product/project.assets.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $libraries=$restore.libraries.PSObject.Properties.Name
        $frameworks=$restore.project.frameworks.PSObject.Properties.Value
        $frameworkReferences=@(foreach($framework in $frameworks){$framework.frameworkReferences.PSObject.Properties.Name})
        $hasPhone=[bool]($libraries -match '^SonicRoute\.AndroidAudio/')
        $aotPack="^runtime\.win-$($variant.Architecture)\.Microsoft\.DotNet\.ILCompiler/"
        if($hasPhone -ne ($variant.Edition -eq 'Full') -or !($libraries -match $aotPack) -or
            $libraries -match '^(NAudio[^/]*|System\.Management|Microsoft\.WindowsDesktop\.App[^/]*)/' -or
            $frameworkReferences -match '^Microsoft\.WindowsDesktop\.App'){
            throw "Unexpected dependency graph for $($variant.Asset)."
        }
        if (Test-Path -LiteralPath (Join-Path $destination 'AndroidRuntime')) { throw 'Single-EXE publish contains obsolete loose phone components.' }
        Copy-Item -LiteralPath (Join-Path $destination 'SonicRoute.exe') -Destination (Join-Path $assets $variant.Asset)
    }
    & "$PSScriptRoot/New-UpdateManifest.ps1" -AssetsDirectory $assets -Version $version -Channel $Channel
    $after=Get-ReleaseSourceState $root
    if($before.Commit -ne $after.Commit -or $before.Tree -ne $after.Tree -or $before.Clean -ne $after.Clean -or
        $before.WorkingSetHash -ne $after.WorkingSetHash){throw 'Source changed during the build; do not publish these artifacts.'}
    $assetNames=@($matrix.Asset)+@('SonicRoute-update.json','SHA256SUMS.txt')
    $receiptAssets=foreach($name in $assetNames){
        $item=Get-Item -LiteralPath (Join-Path $assets $name)
        @{name=$item.Name;size=$item.Length;sha256=(Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
    }
    $receipt=[ordered]@{schemaVersion=1;version=$version;channel=$Channel;commit=$before.Commit;tree=$before.Tree;clean=$before.Clean;solutionBuildVerified=$true;
        workingSetSha256=$before.WorkingSetHash;sdk=(& $dotnet --version|Out-String).Trim();assets=@($receiptAssets)}
    [IO.File]::WriteAllText((Join-Path $output 'build-receipt.json'),($receipt|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
} finally {$env:DOTNET_ROOT=$priorDotnetRoot;Pop-Location}
