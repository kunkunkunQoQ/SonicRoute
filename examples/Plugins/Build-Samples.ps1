# Build importable x64 samples without installing or enabling them.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. "$repo/packaging/WorkspaceOutputs.ps1"
$root = Resolve-WorkspaceOutputsRoot -StartPath $repo
Initialize-SharedDotnetCache -OutputsRoot $root
$slot = Resolve-ManagedRunDirectory -OutputsRoot $root -SlotName 'plugin-samples'
$null = New-Item -ItemType Directory -Path "$slot/Gain" -Force
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet).Source }
$oldPath,$oldLib,$oldIlc = $env:PATH,$env:LIB,$env:IlcUseEnvironmentalTools
Push-Location -LiteralPath $repo
try {
    . ./Native/Set-Phase1Toolchain.ps1 -Architecture x64
    Copy-Item -LiteralPath examples/Plugins/Gain/plugin.json -Destination "$slot/Gain"
    & cl.exe /nologo /LD /O2 /MT "/Fo$slot/Gain.obj" examples/Plugins/Gain/Gain.c /link "/out:$slot/Gain/Gain.dll" "/implib:$slot/Gain.lib"
    if ($LASTEXITCODE) { throw "Gain failed" }
    & $dotnet publish examples/Plugins/Probe/Probe.csproj -c Release -r win-x64 -p:PublishAot=true -p:IlcUseEnvironmentalTools=true -o "$slot/Probe"
    if ($LASTEXITCODE) { throw "Probe failed" }
    & $dotnet publish examples/Plugins/Studio/Studio.csproj -c Release -r win-x64 -p:PublishAot=true -p:IlcUseEnvironmentalTools=true -o "$slot/Studio"
    if ($LASTEXITCODE) { throw "Studio failed" }
    foreach ($name in 'Gain','Probe','Studio') {
        [IO.Compression.ZipFile]::CreateFromDirectory("$slot/$name", "$slot/$name.srplugin")
        Get-FileHash -LiteralPath "$slot/$name.srplugin"
    }
}
finally {
    Pop-Location
    $env:PATH,$env:LIB,$env:IlcUseEnvironmentalTools = $oldPath,$oldLib,$oldIlc
}
