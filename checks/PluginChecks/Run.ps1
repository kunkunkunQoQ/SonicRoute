param([ValidateSet('Full','Lite')][string]$Edition = 'Full')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. "$repo/packaging/WorkspaceOutputs.ps1"
$root = Resolve-WorkspaceOutputsRoot -StartPath $repo
Initialize-SharedDotnetCache -OutputsRoot $root
$slot = Resolve-ManagedRunDirectory -OutputsRoot $root -SlotName "plugin-checks-$($Edition.ToLowerInvariant())"
$null = New-Item -ItemType Directory -Force -Path "$slot/gain"
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet).Source }
$oldPath,$oldLib,$oldInclude,$oldIlc,$oldRoot = $env:PATH,$env:LIB,$env:INCLUDE,$env:IlcUseEnvironmentalTools,$env:DOTNET_ROOT
Push-Location -LiteralPath $repo
try {
    . ./Native/Set-Phase1Toolchain.ps1 -Architecture x64
    Copy-Item -LiteralPath examples/Plugins/Gain/plugin.json -Destination "$slot/gain"
    foreach ($test in @('examples/Plugins/Gain/Gain.c','checks/PluginChecks/Fault.c','checks/PluginChecks/Lifecycle.c')) {
        $name = [IO.Path]::GetFileNameWithoutExtension($test)
        & cl.exe /nologo /LD /O2 /MT "/Fo$slot/$name.obj" $test /link "/out:$slot/gain/$name.dll" "/implib:$slot/$name.lib"
        if ($LASTEXITCODE) { throw "C fixture failed" }
    }
    & $dotnet publish examples/Plugins/Probe/Probe.csproj -c Release -r win-x64 --self-contained false -o "$slot/probe" "-p:SonicRouteEdition=$Edition"
    if ($LASTEXITCODE) { throw "Probe failed" }
    $env:DOTNET_ROOT = Split-Path -Parent $dotnet
    $junction = New-Item -ItemType Junction -Path "$slot/junction" -Target "$slot/probe"
    try { & $dotnet run --project checks/PluginChecks -c Release "-p:SonicRouteEdition=$Edition" -- $slot }
    finally { [IO.Directory]::Delete($junction.FullName) }
    if ($LASTEXITCODE) { throw "Plugin checks failed" }
}
finally {
    Pop-Location
    $env:PATH,$env:LIB,$env:INCLUDE,$env:IlcUseEnvironmentalTools,$env:DOTNET_ROOT = $oldPath,$oldLib,$oldInclude,$oldIlc,$oldRoot
}
