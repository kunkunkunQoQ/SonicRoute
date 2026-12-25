[CmdletBinding()]
param(
    [string]$ProjectRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
)

$ErrorActionPreference = 'Stop'
$langDir = Join-Path $ProjectRoot 'shared/Localization/Lang'
$navigation = Join-Path $ProjectRoot 'Native/Product/Views/PhoneDevicePageView.Navigation.cs'
$files = Get-ChildItem -LiteralPath $langDir -Filter '*.json' | Sort-Object Name
if ($files.Count -ne 9) { throw "Expected 9 product language files, found $($files.Count)." }
foreach ($file in $files) {
    $json = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace($json.'Phone.SrapTab')) {
        throw "Missing Phone.SrapTab in $($file.Name)."
    }
    if ($json.'Phone.SrapTab' -ne 'SonicRoute App') {
        throw "Phone.SrapTab must keep the companion brand in $($file.Name)."
    }
}
$source = Get-Content -LiteralPath $navigation -Raw
if ($source -notmatch 'new\(AndroidConnectionTab, "Phone\.SrapTab", UiIcon\.Android\)') {
    throw 'The Android platform tab is not wired to Phone.SrapTab.'
}
Write-Output "PASS phone platform label localization ($($files.Count) languages)"
