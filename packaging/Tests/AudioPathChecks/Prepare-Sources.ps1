param([string]$SourceRoot, [string]$OutputDirectory, [string]$Revision = '')
$ErrorActionPreference = 'Stop'
$SourceRoot = [IO.Path]::GetFullPath($SourceRoot)
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$encoding = [Text.UTF8Encoding]::new($false)
function Read-Source([string]$relative) {
    if ($Revision) {
        $info = [Diagnostics.ProcessStartInfo]::new('git')
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $info.RedirectStandardError = $true
        $info.StandardOutputEncoding = $info.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
        foreach ($argument in @('-C', $SourceRoot, 'show', "${Revision}:$relative")) { $info.ArgumentList.Add($argument) }
        $process = [Diagnostics.Process]::Start($info)
        try {
            $content = $process.StandardOutput.ReadToEnd()
            $errorText = $process.StandardError.ReadToEnd()
            $process.WaitForExit()
            if ($process.ExitCode) { throw "Cannot read $relative from ${Revision}: $errorText" }
            return $content.TrimStart([char]0xFEFF)
        }
        finally { $process.Dispose() }
    }
    return [IO.File]::ReadAllText((Join-Path $SourceRoot $relative))
}
$core = @('AudioService.cs', 'Interop/ComInterop.cs', 'Models/AudioAppInfo.cs',
    'Models/AudioDeviceInfo.cs', 'Compat/MathEx.cs', 'Compat/Net48CompilerShims.cs', 'Compat/AppInfo.cs')
$legacy = @('SystemVolumeService.cs', 'GlobalMicMuteService.cs', 'SessionVolumeService.cs',
    'Interop/WasapiInterfaces.cs', 'Interop/AudioNotificationInterfaces.cs', 'Interop/ISimpleAudioVolume.cs',
    'Interop/PolicyConfigClient.cs', 'Compat/CompatEnv.cs')
if ($Revision) {
    # Historical revisions predate the test-only fixture directory.
    $files = ($core + $legacy) | ForEach-Object { "SonicRoute.Core/$_" }
} else {
    $files = @($core + 'AudioAppCatalog.cs' + 'Interop/AudioPolicyConfig.cs' | ForEach-Object { "SonicRoute.Core/$_" })
    $files += ($legacy + 'LegacyAudioCatalog.cs' + 'LegacyComInterop.cs') | ForEach-Object {
        "packaging/Tests/LegacyAudio/$([IO.Path]::GetFileName($_))"
    }
}
foreach ($file in $files) {
    $text = Read-Source $file
    # Use fake device, COM release and policy boundaries for the historical checks.
    $text = $text.Replace('new MMDeviceEnumeratorComObject()', 'AudioPathChecks.Boundary.CreateEnumerator()')
    $text = $text.Replace('Marshal.ReleaseComObject(', 'AudioPathChecks.Boundary.Release(')
    $text = $text.Replace('new PolicyConfigClient()', 'AudioPathChecks.Boundary.CreatePolicyClient()')
    $name = [IO.Path]::GetFileName($file)
    [IO.File]::WriteAllText((Join-Path $OutputDirectory $name), $text, $encoding)
    Write-Output $name
}
