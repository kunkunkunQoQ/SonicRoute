param([string]$ReferenceDirectory, [string]$JdkBinDirectory, [switch]$KeepWorkDirectory)
$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
. (Join-Path $repositoryRoot 'packaging\WorkspaceOutputs.ps1')
$outputsRoot = Resolve-WorkspaceOutputsRoot -StartPath $repositoryRoot
$containerRoot = Resolve-WorkspaceContainerRoot -StartPath $repositoryRoot
$sdkFiles = @('platforms\android-36\android.jar','build-tools\36.0.0\lib\d8.jar')
function Resolve-AndroidSdkRoot {
    param([string]$ExplicitDir)
    $candidates = [Collections.Generic.List[string]]::new()
    if ($ExplicitDir) {
        $full = [IO.Path]::GetFullPath($ExplicitDir)
        $candidates.Add($full)
        $candidates.Add((Join-Path $full 'tools\sdk'))
    } else {
        $candidates.Add((Join-Path $outputsRoot 'cache\native-sdk-tools\android-sdk'))
        if ($env:ANDROID_HOME) { $candidates.Add([IO.Path]::GetFullPath($env:ANDROID_HOME)) }
        $localSdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
        if ($localSdk) { $candidates.Add($localSdk) }
        $candidates.Add((Join-Path $containerRoot 'android-audio-test\tools\sdk'))
    }
    foreach ($c in $candidates) {
        if ((Test-Path -LiteralPath (Join-Path $c $sdkFiles[0]) -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $c $sdkFiles[1]) -PathType Leaf)) {
            return $c
        }
    }
    return $candidates[0]
}
$reference = Resolve-AndroidSdkRoot -ExplicitDir $ReferenceDirectory
$copied = @()
foreach ($relative in $sdkFiles) {
    $destination = Join-Path $reference $relative
    if (!(Test-Path -LiteralPath $destination)) { throw ('Missing read-only SDK input: ' + $destination) }
    $hash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
    $copied += @{Path=$relative;SHA256=$hash}
}
$work = Resolve-ManagedRunDirectory -OutputsRoot $outputsRoot -SlotName 'catalog-build'
$classes = Join-Path $work 'classes'
$stubs = Join-Path $work 'stubs'
$dex = Join-Path $work 'dex'
$runtime = Join-Path $repositoryRoot 'AndroidRuntime'
$catalogName = 'sonicroute-catalog.jar'
$manifestPath = Join-Path $repositoryRoot 'SonicRoute.AndroidAudio/AndroidRuntime.files.json'
$succeeded = $false
try {
    New-Item -ItemType Directory -Path $classes,$stubs,$dex,$runtime -Force | Out-Null
    $jdkBin = if ($JdkBinDirectory) { [IO.Path]::GetFullPath($JdkBinDirectory) } elseif ($env:JAVA_HOME) { Join-Path $env:JAVA_HOME 'bin' } else { 'C:\Program Files\BellSoft\LibericaJDK-21\bin' }
    $androidJar = Join-Path $reference $sdkFiles[0]
    $stubRoot = Join-Path $repositoryRoot 'android-helper\compile-stubs'
    $classpath = $androidJar
    $d8Args = @('--min-api', '30', '--lib', $androidJar, '--output', $dex)
    if (Test-Path -LiteralPath $stubRoot) {
        $stubSources = @(Get-ChildItem -LiteralPath $stubRoot -Filter '*.java' -File -Recurse | ForEach-Object FullName)
        if ($stubSources.Count -gt 0) {
            & (Join-Path $jdkBin 'javac.exe') '-J-Duser.language=en' '-J-Duser.country=US' --release 8 -encoding UTF-8 -cp $androidJar -d $stubs @stubSources
            if ($LASTEXITCODE -ne 0) { throw 'Catalogue stub compilation failed' }
            $stubJar = Join-Path $work 'compile-stubs.jar'
            & (Join-Path $jdkBin 'jar.exe') cf $stubJar -C $stubs .
            if ($LASTEXITCODE -ne 0) { throw 'Catalogue stub archive failed' }
            $classpath = $androidJar + [IO.Path]::PathSeparator + $stubs
            $d8Args += @('--classpath', $stubJar)
        }
    }
    $helperRoot = Join-Path $repositoryRoot 'android-helper'
    $helperTopSources = @(Get-ChildItem -LiteralPath $helperRoot -Filter '*.java' -File | ForEach-Object FullName)
    $helperSrcRoot = Join-Path $helperRoot 'src'
    $helperPkgSources = if (Test-Path -LiteralPath $helperSrcRoot) {
        @(Get-ChildItem -LiteralPath $helperSrcRoot -Filter '*.java' -File -Recurse | ForEach-Object FullName)
    } else {
        @()
    }
    $helperSources = @($helperTopSources + $helperPkgSources)
    & (Join-Path $jdkBin 'javac.exe') '-J-Duser.language=en' '-J-Duser.country=US' --release 8 -encoding UTF-8 -cp $classpath -d $classes @helperSources
    if ($LASTEXITCODE -ne 0) { throw 'Catalogue compilation failed' }
    $helperClasses = @(Get-ChildItem -LiteralPath $classes -Filter '*.class' -File -Recurse | ForEach-Object FullName)
    & (Join-Path $jdkBin 'java.exe') -cp (Join-Path $reference $sdkFiles[1]) com.android.tools.r8.D8 @d8Args @helperClasses
    if ($LASTEXITCODE -ne 0) { throw 'Catalogue dex failed' }
    $catalogJar = Join-Path $work $catalogName
    & (Join-Path $jdkBin 'jar.exe') --create --date=2026-01-01T00:00:00Z --file $catalogJar -C $dex classes.dex
    if ($LASTEXITCODE -ne 0) { throw 'Catalogue archive failed' }
    $copied | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $work 'catalog-sdk-manifest.json') -Encoding utf8

    $publishedJar = Join-Path $runtime $catalogName
    $previousJar = Join-Path $work 'previous-catalog.jar'
    $previousManifest = Join-Path $work 'previous-runtime-manifest.json'
    if (Test-Path -LiteralPath $publishedJar -PathType Leaf) {
        Copy-Item -LiteralPath $publishedJar -Destination $previousJar
    }
    if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
        Copy-Item -LiteralPath $manifestPath -Destination $previousManifest
    }
    $localDotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
    $dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { (Get-Command dotnet).Source }
    try {
        Copy-Item -LiteralPath $catalogJar -Destination $publishedJar -Force
        & $dotnet msbuild (Join-Path $repositoryRoot 'build\AndroidRuntime.targets') -t:RefreshAndroidRuntimeReference -nologo
        if ($LASTEXITCODE -ne 0) { throw 'Catalogue manifest generation failed' }
    } catch {
        if (Test-Path -LiteralPath $previousJar -PathType Leaf) {
            Copy-Item -LiteralPath $previousJar -Destination $publishedJar -Force
        } else {
            Remove-Item -LiteralPath $publishedJar -Force -ErrorAction SilentlyContinue
        }
        if (Test-Path -LiteralPath $previousManifest -PathType Leaf) {
            Copy-Item -LiteralPath $previousManifest -Destination $manifestPath -Force
        }
        throw
    }
    $succeeded = $true
} finally {
    if ($succeeded -and -not $KeepWorkDirectory) {
        Remove-OutputsDirectorySafe -TargetPath $work
    }
}
