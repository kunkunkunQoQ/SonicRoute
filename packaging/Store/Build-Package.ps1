param(
    [ValidateSet('Full', 'Lite')]
    [string]$Edition='Full',
    [string]$PublishDirectory,
    [string]$OutputDirectory,
    [string]$PackageVersion,
    [string]$SdkDirectory,
    [string]$ManifestPath,
    [string]$IdentityName,
    [string]$Publisher,
    [string]$DisplayName,
    [switch]$Reuse
)
$ErrorActionPreference='Stop'
$repoRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
. (Join-Path $repoRoot 'packaging\WorkspaceOutputs.ps1')
$outputsRoot=Resolve-WorkspaceOutputsRoot -StartPath $repoRoot
$nativeOutput=Join-Path $outputsRoot 'native-product-stable'
if(-not $PublishDirectory){
    $PublishDirectory=Join-Path $nativeOutput "candidate/$Edition-x64"
}
if(-not $ManifestPath){
    $manifestFile=if($Edition -eq 'Lite'){'AppxManifest.Lite.xml'}else{'AppxManifest.xml'}
    $ManifestPath=Join-Path $PSScriptRoot $manifestFile
}
if(-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)){throw "Missing Store manifest: $ManifestPath"}
[xml]$versionProperties=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '../../build/Version.props'))
$sourceVersion=[string]$versionProperties.Project.PropertyGroup.SonicRouteVersion
if($sourceVersion -notmatch '^\d+\.\d+(\.\d+)?$'){throw 'Invalid version in build/Version.props.'}
if(-not $PackageVersion){
    # Map leading-zero two-part versions (e.g. 2.01 -> 2.0.1.0) so Store revisions increment monotonically.
    if($sourceVersion -match '^(\d+)\.0(\d+)$'){
        $PackageVersion='{0}.0.{1}.0' -f $Matches[1],[int]$Matches[2]
    }else{
        $sourceNumber=[Version]::Parse($sourceVersion)
        $PackageVersion='{0}.{1}.{2}.0' -f $sourceNumber.Major,$sourceNumber.Minor,[Math]::Max(0,$sourceNumber.Build)
    }
}
if($PackageVersion -notmatch '^\d+\.\d+\.\d+\.0$'){throw 'Use a four-part Store version ending in .0.'}
$version=[Version]::Parse($PackageVersion)
$directoryVersion=$version.ToString($(if($version.Build -gt 0){3}else{2}))
$editionDirSuffix=if($Edition -eq 'Lite'){'-Lite'}else{''}
$storeFolder='v'+$directoryVersion+$editionDirSuffix
if(-not $OutputDirectory){$OutputDirectory=Join-Path $nativeOutput ('store/'+$storeFolder)}
if($version.Major -gt 65535 -or $version.Minor -gt 65535 -or $version.Build -gt 65535){throw 'Package version component exceeds 65535.'}
$publish=[IO.Path]::GetFullPath($PublishDirectory)
$output=[IO.Path]::GetFullPath($OutputDirectory)
$exe=Join-Path $publish 'SonicRoute.exe'
if(-not (Test-Path -LiteralPath $exe)){throw "Publish the $Edition x64 single-file application first."}
# Validate the matching NET10 x64 edition (Full or Lite) against the Version.props PE identity
# before creating any package files; Store manifest Version is mapped separately above.
. "$PSScriptRoot/../Updates/ReleaseLayout.ps1"
Assert-ReleaseExecutable $exe 'x64' $Edition 'net10' $sourceVersion
if(-not $SdkDirectory){
    $sdkRoot=Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
    $sdk=Get-ChildItem -LiteralPath $sdkRoot -Directory|Where-Object {
        $_.Name -match '^10\.0\.\d+\.0$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'x64/makepri.exe')) -and (Test-Path -LiteralPath (Join-Path $_.FullName 'x64/makeappx.exe'))
    }|Sort-Object {[Version]$_.Name} -Descending|Select-Object -First 1
    if(-not $sdk){throw 'Windows SDK packaging tools are required.'}
    $SdkDirectory=Join-Path $sdk.FullName 'x64'
}
$makepri=Join-Path $SdkDirectory 'makepri.exe'; $makeappx=Join-Path $SdkDirectory 'makeappx.exe'
if(-not (Test-Path -LiteralPath $makepri) -or -not (Test-Path -LiteralPath $makeappx)){throw 'SDK packaging tools are missing.'}
if(Test-Path -LiteralPath $output){
    if(-not $Reuse){throw 'Use a new output directory; existing packages are retained.'}
    Assert-ManagedOutputReuse -OutputsRoot $outputsRoot -TargetPath $output -StoreFolder $storeFolder
    $outputPrefix=$output.TrimEnd('\','/')+'\'
    foreach($source in @($exe,$ManifestPath,$makepri,$makeappx)){
        if([IO.Path]::GetFullPath($source).StartsWith($outputPrefix,[StringComparison]::OrdinalIgnoreCase)){
            throw 'The package input must be outside the output being reused.'
        }
    }
    Remove-OutputsDirectorySafe -TargetPath $output
}
$package=Join-Path $output 'package'
New-Item -ItemType Directory -Path $package -Force|Out-Null
Copy-Item -LiteralPath $exe -Destination (Join-Path $package 'SonicRoute.exe')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../../LICENSE') -Destination (Join-Path $package 'LICENSE')
[xml]$manifest=[IO.File]::ReadAllText([IO.Path]::GetFullPath($ManifestPath))
$manifest.Package.Identity.SetAttribute('Version',$PackageVersion)
if($IdentityName){$manifest.Package.Identity.SetAttribute('Name',$IdentityName)}
if($Publisher){$manifest.Package.Identity.SetAttribute('Publisher',$Publisher)}
if($DisplayName){
    $manifest.Package.Properties.DisplayName=$DisplayName
    $ns=New-Object System.Xml.XmlNamespaceManager($manifest.NameTable)
    $ns.AddNamespace('uap','http://schemas.microsoft.com/appx/manifest/uap/windows10')
    $ns.AddNamespace('desktop','http://schemas.microsoft.com/appx/manifest/desktop/windows10')
    $visual=$manifest.SelectSingleNode('//uap:VisualElements',$ns)
    if($visual){$visual.SetAttribute('DisplayName',$DisplayName)}
    $startup=$manifest.SelectSingleNode('//desktop:StartupTask',$ns)
    if($startup){$startup.SetAttribute('DisplayName',"$DisplayName (Microsoft Store)")}
}
$manifestPath=Join-Path $package 'AppxManifest.xml'
$manifest.Save($manifestPath)
& (Join-Path $PSScriptRoot 'Generate-Assets.ps1') -AssetsDirectory (Join-Path $package 'Assets')
$config=Join-Path $output 'priconfig.xml'
& $makepri createconfig /cf $config /dq zh-CN > (Join-Path $output 'makepri-config.log') 2>&1
if($LASTEXITCODE -ne 0){throw 'PRI configuration failed.'}
& $makepri new /pr $package /cf $config /mn $manifestPath /of (Join-Path $package 'resources.pri') > (Join-Path $output 'makepri-build.log') 2>&1
if($LASTEXITCODE -ne 0){throw 'PRI generation failed.'}
& $makepri dump /if (Join-Path $package 'resources.pri') /of (Join-Path $output 'resources-dump.xml') > (Join-Path $output 'makepri-dump.log') 2>&1
if($LASTEXITCODE -ne 0){throw 'PRI validation dump failed.'}
$msixEditionSuffix=if($Edition -eq 'Lite'){'-Lite'}else{''}
$msix=Join-Path $output ('SonicRoute-v'+$PackageVersion+$msixEditionSuffix+'-x64-unsigned.msix')
& $makeappx pack /d $package /p $msix > (Join-Path $output 'makeappx.log') 2>&1
if($LASTEXITCODE -ne 0){throw 'MSIX packing or manifest validation failed.'}
Write-Output $msix
