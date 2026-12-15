[CmdletBinding()]
param(
    [ValidateSet('Full','Lite')][string]$Edition = 'Full',
    [ValidateSet('x64','arm64')][string]$Architecture = 'x64',
    [string]$OutputRoot,
    [string]$VsRoot,
    [string]$ToolCache,
    [string]$Dotnet,
    [string]$PublishDirectory,
    [ValidateSet('Stable','Beta')][string]$Channel = 'Stable'
)

$ErrorActionPreference = 'Stop'
$params = @{
    Edition         = $Edition
    Architecture    = $Architecture
    Channel         = $Channel
    ExcludeHolidays = $true
}
if ($OutputRoot) { $params.OutputRoot = $OutputRoot }
if ($VsRoot) { $params.VsRoot = $VsRoot }
if ($ToolCache) { $params.ToolCache = $ToolCache }
if ($Dotnet) { $params.Dotnet = $Dotnet }
if ($PublishDirectory) { $params.PublishDirectory = $PublishDirectory }

& (Join-Path $PSScriptRoot 'Build-Product.ps1') @params
