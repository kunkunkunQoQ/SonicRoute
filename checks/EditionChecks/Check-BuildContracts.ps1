param([Parameter(Mandatory)][string]$DotnetPath, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
. (Join-Path $repo 'packaging\WorkspaceOutputs.ps1')
$lab = Resolve-WorkspaceContainerRoot -StartPath $repo
$outputsRoot = Resolve-WorkspaceOutputsRoot -StartPath $repo
if ($OutputDirectory) {
    $candidate = [IO.Path]::GetFullPath($OutputDirectory)
    if (!$candidate.StartsWith($lab + '\',[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a new fixture directory inside the Lab.'
    }
}
$output = Resolve-ManagedRunDirectory -OutputsRoot $outputsRoot -SlotName 'build-contracts' -ExplicitDirectory $OutputDirectory -AlreadyExistsMessage 'Choose a new fixture directory inside the Lab.'
New-Item -ItemType Directory -Path $output | Out-Null
Initialize-SharedDotnetCache -OutputsRoot $outputsRoot
$project = Join-Path $repo 'Native/Product/Product.csproj'
$results = [Collections.Generic.List[string]]::new()
function Check([bool]$Success,[string]$Message) {
    if (!$Success) { throw ('FAIL ' + $Message) }
    $results.Add($Message)
    Write-Output ('PASS ' + $Message)
}
# Evaluate the actual SDK globs and imported targets in both editions.
foreach ($edition in 'Full','Lite') {
    $json = & $DotnetPath msbuild $project -nologo "-p:SonicRouteEdition=$edition" -p:Configuration=Release -p:SonicRouteReleaseChannel=Stable `
        -getProperty:ApplicationIcon,UseWPF,PublishAot,SonicRouteIncludeHolidays,SonicRouteIncludePlugins,DefineConstants -getItem:Compile,EmbeddedResource,BuiltinLanguage,ProjectReference
    if ($LASTEXITCODE) { throw "Cannot evaluate the $edition project." }
    $graph = ($json -join "`n") | ConvertFrom-Json
    $paths = @($graph.Items.PSObject.Properties | ForEach-Object { $_.Value.FullPath })
    $paths += [IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $project) $graph.Properties.ApplicationIcon))
    $unexpected = @($paths | Where-Object {
        !$_.StartsWith($repo + '\',[StringComparison]::OrdinalIgnoreCase) -or
        $_.Substring($repo.Length + 1) -notmatch '^(Native|shared|build|packaging|StoreInterop|SonicRoute\.(Core|AndroidAudio))\\|^LICENSE$'
    })
    if ($unexpected.Count) { throw "Unexpected $edition build inputs: $unexpected" }
    Check ($graph.Properties.UseWPF -ne 'true' -and $graph.Properties.PublishAot -eq 'true') `
        "$edition AOT inputs stay in product and shared directories"
    $phone = @($paths | Where-Object { $_ -match '\\SonicRoute\.AndroidAudio\\' })
    Check (($phone.Count -gt 0) -eq ($edition -eq 'Full')) "$edition phone dependency matches the selected edition"
    Check ($graph.Items.BuiltinLanguage.Count -eq 9) "$edition selects all nine language tables"
    Check ($graph.Properties.SonicRouteIncludeHolidays -eq 'false' -and
        ($graph.Properties.DefineConstants -split ';') -notcontains 'SONICROUTE_HOLIDAYS' -and
        !($graph.Items.Compile.FullPath -match '\\Ui\\Holidays\\')) "$edition excludes holiday code by default"
    Check ($graph.Properties.SonicRouteIncludePlugins -eq 'false' -and
        ($graph.Properties.DefineConstants -split ';') -notcontains 'SONICROUTE_PLUGINS' -and
        !($graph.Items.Compile.FullPath -match '\\Plugins\\|\\PluginsPageView|\\MainWindowShell\.Plugins\.cs$')) "$edition excludes plugin code in Stable"

    $betaJson = & $DotnetPath msbuild $project -nologo "-p:SonicRouteEdition=$edition" -p:Configuration=Release -p:SonicRouteReleaseChannel=Beta `
        -getProperty:SonicRouteIncludePlugins,DefineConstants -getItem:Compile
    if ($LASTEXITCODE) { throw "Cannot evaluate the $edition Beta project." }
    $betaGraph = ($betaJson -join "`n") | ConvertFrom-Json
    Check ($betaGraph.Properties.SonicRouteIncludePlugins -eq 'true' -and
        ($betaGraph.Properties.DefineConstants -split ';') -contains 'SONICROUTE_PLUGINS' -and
        ($betaGraph.Items.Compile.FullPath -match '\\Plugins\\PluginHost\.cs$')) "$edition includes plugin code in Beta"
}

$log = Join-Path $output 'invalid-edition.log'
& $DotnetPath msbuild $project -t:ValidateSonicRouteEdition -p:SonicRouteEdition=Unknown -p:TargetFramework=net10.0-windows *> $log
Check ($LASTEXITCODE -ne 0 -and (Get-Content -LiteralPath $log -Raw).Contains('SonicRouteEdition must be Full or Lite.')) 'unknown editions fail before compilation'

$publish = Join-Path $output 'mixed-publish'
New-Item -ItemType Directory -Path (Join-Path $publish 'AndroidRuntime') | Out-Null
$owned = Join-Path $publish 'AndroidRuntime/fixture.txt'
'Keep this fixture' | Set-Content -LiteralPath $owned
$before = (Get-FileHash -LiteralPath $owned).Hash
$log = Join-Path $output 'mixed-publish.log'
& $DotnetPath msbuild $project -t:RejectPhoneFilesInLiteOutput -p:SonicRouteEdition=Lite -p:TargetFramework=net10.0-windows ('-p:PublishDir=' + $publish + '\') *> $log
Check ($LASTEXITCODE -ne 0 -and (Get-Content -LiteralPath $log -Raw).Contains('Lite output contains phone files') -and
    (Get-FileHash -LiteralPath $owned).Hash -ceq $before) 'Lite rejects a phone-containing output without deleting existing files'

# Remove only the junction after checking rejection so the output slot can be reused.
$target = Join-Path $output 'junction-target'
New-Item -ItemType Directory -Path $target | Out-Null
$link = Join-Path $output 'linked-build-root'
New-Item -ItemType Junction -Path $link -Target $target | Out-Null
$rejected = $false
try { & (Join-Path $repo 'packaging/Build-Edition.ps1') -Edition Lite -OutputRoot $link }
catch { $rejected = $_.Exception.Message -eq 'Edition output paths cannot contain links or junctions.' }
finally { [IO.Directory]::Delete($link) }
Check ($rejected -and @(Get-ChildItem -LiteralPath $target -Force).Count -eq 0) 'linked output roots are rejected before any build or output write'

$rejected = $false
try { & (Join-Path $repo 'packaging/Build-Edition.ps1') -Edition Lite -OutputRoot (Split-Path -Parent $lab) }
catch { $rejected = $_.Exception.Message -eq 'Edition artifacts must stay inside the Lab.' }
Check $rejected 'output roots outside the authorized workspace are rejected'

[ordered]@{Created=(Get-Date -Format o);Assertions=$results.Count;Results=$results;DeviceAccess=$false;
    ProductLaunched=$false;JunctionTarget=$target} |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $output 'result.json') -Encoding utf8

# GitHub Actions propagates the last native exit code, here from the expected Lite rejection.
exit 0
