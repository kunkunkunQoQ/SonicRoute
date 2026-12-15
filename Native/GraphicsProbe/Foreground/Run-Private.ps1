param([Parameter(Mandatory)][string]$Executable,[Parameter(Mandatory)][string]$LogPath)
$ErrorActionPreference='Stop'
if (!('PrivateDesktopLauncher' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot '../../Measurements/PrivateDesktopLauncher.cs') }
$exe=(Resolve-Path -LiteralPath $Executable).Path
$log=[IO.Path]::GetFullPath($LogPath)
$result=[PrivateDesktopLauncher]::Run($exe,('"{0}"' -f $log),[IO.Path]::GetDirectoryName($exe),15000)
Get-Content -Encoding utf8 -LiteralPath $log
exit $result
