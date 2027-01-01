param([ValidateSet('Full','Lite')][string]$Edition = 'Full')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. "$repo/packaging/WorkspaceOutputs.ps1"
$root = Resolve-WorkspaceOutputsRoot -StartPath $repo
Initialize-SharedDotnetCache -OutputsRoot $root
$slot = Resolve-ManagedRunDirectory -OutputsRoot $root -SlotName ("plugin-sdk-" + [Guid]::NewGuid().ToString('N'))
$sdk = Join-Path $repo 'examples/Plugins/Sdk'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet).Source }
$oldPath,$oldLib,$oldInclude,$oldIlc,$oldRoot = $env:PATH,$env:LIB,$env:INCLUDE,$env:IlcUseEnvironmentalTools,$env:DOTNET_ROOT
Push-Location -LiteralPath $repo
try {
    . ./Native/Set-Phase1Toolchain.ps1 -Architecture x64
    $headers = "$SdkRoot/Include/$($kit.Name)"
    $env:INCLUDE = "$($msvc.FullName)/include;$headers/ucrt;$headers/shared;$headers/um;$env:INCLUDE"
    $null = New-Item -ItemType Directory -Path $slot -Force
    foreach ($mode in 'c','cpp') {
        $language = if ($mode -eq 'c') { @('/TC','/std:c11') } else { @('/TP','/std:c++17') }
        & cl.exe /nologo /LD /O2 /MT @language "/Fo$slot/$mode.obj" "$sdk/native/trim.c" /link "/out:$slot/$mode.dll" "/implib:$slot/$mode.lib"
        if ($LASTEXITCODE) { throw "DSP build failed for $mode" }
    }
    & $dotnet publish "$sdk/probe/ProbeSdk.csproj" -c Release -r win-x64 --self-contained false -o "$slot/probe" "-p:SonicRouteEdition=$Edition"
    if ($LASTEXITCODE) { throw "SDK build failed" }
    $env:DOTNET_ROOT = Split-Path -Parent $dotnet
    & $dotnet run --project checks/PluginChecks -c Release "-p:SonicRouteEdition=$Edition" -- --sdk $sdk $slot
    if ($LASTEXITCODE) { throw "SDK checks failed" }
}
finally {
    Pop-Location
    $env:PATH,$env:LIB,$env:INCLUDE,$env:IlcUseEnvironmentalTools,$env:DOTNET_ROOT = $oldPath,$oldLib,$oldInclude,$oldIlc,$oldRoot
    Assert-NoActiveProcessInDirectory -DirectoryPath $slot
    Remove-OutputsDirectorySafe -TargetPath $slot
}
