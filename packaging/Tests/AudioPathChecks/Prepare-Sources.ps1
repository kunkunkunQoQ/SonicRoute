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
$files = @('AudioService.cs', 'SystemVolumeService.cs', 'GlobalMicMuteService.cs', 'SessionVolumeService.cs',
    'Interop/WasapiInterfaces.cs', 'Interop/AudioNotificationInterfaces.cs', 'Interop/ComInterop.cs',
    'Interop/ISimpleAudioVolume.cs', 'Interop/PolicyConfigClient.cs', 'Models/AudioAppInfo.cs',
    'Models/AudioDeviceInfo.cs', 'Compat/MathEx.cs', 'Compat/CompatEnv.cs', 'Compat/Net48CompilerShims.cs', 'Compat/AppInfo.cs')
if (!$Revision) { $files += 'AudioAppCatalog.cs' }
foreach ($file in $files) {
    $text = Read-Source "SonicRoute.Core/$file"
    # Only OS construction/release boundaries are substituted. Method bodies, locks,
    # cache rules, retries and checked operations are compiled from the product sources.
    $text = $text.Replace('new MMDeviceEnumeratorComObject()', 'AudioPathChecks.Boundary.CreateEnumerator()')
    $text = $text.Replace('Marshal.ReleaseComObject(', 'AudioPathChecks.Boundary.Release(')
    $text = $text.Replace('new PolicyConfigClient()', 'AudioPathChecks.Boundary.CreatePolicyClient()')
    $name = [IO.Path]::GetFileName($file)
    [IO.File]::WriteAllText((Join-Path $OutputDirectory $name), $text, $encoding)
    Write-Output $name
}
