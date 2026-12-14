# Builds the SonicRoute Virtual Microphone driver (requires VS 2022 + WDK).
# Usage: .\build.ps1 [-Configuration Release] [-Platform x64]
param(
    [string]$Configuration = "Release",
    [string]$Platform = "x64"
)

$ErrorActionPreference = "Stop"
$solution = Join-Path $PSScriptRoot "SonicRouteVirtualMic\SonicRouteVirtualMic.sln"

# Locate MSBuild via vswhere (ships with VS 2017+).
$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "vswhere.exe not found. Install Visual Studio 2022 with the Desktop C++ workload and the WDK."
}
$msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) {
    throw "MSBuild not found. Install Visual Studio 2022 with the Desktop C++ workload and the WDK."
}

& $msbuild $solution /m /p:Configuration=$Configuration /p:Platform=$Platform
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE."
}

Write-Host "Build succeeded: SonicRouteVirtualMic\$Platform\$Configuration\SonicRouteVirtualMic.sys"
