param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$sourceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$files = @('packaging/Tests/LegacyAudio/AudioMeterService.cs','packaging/Tests/LegacyAudio/MicrophoneStateMonitor.cs',
    'packaging/Tests/LegacyAudio/AudioDeviceNotificationHub.cs',
    'packaging/Tests/LegacyAudio/EndpointVolumeSubscription.cs','packaging/Tests/LegacyAudio/OutputVolumeMonitor.cs',
    'SonicRoute.Core/Compat/MathEx.cs',
    'packaging/Tests/LegacyAudio/AudioNotificationInterfaces.cs','packaging/Tests/LegacyAudio/WasapiInterfaces.cs',
    'SonicRoute.Core/Interop/ComInterop.cs','packaging/Tests/LegacyAudio/LegacyComInterop.cs')
foreach ($file in $files) {
    $text = [IO.File]::ReadAllText((Join-Path $sourceRoot $file))
    # Substitute the native boundaries of the historical monitoring fixtures.
    $enumerator = if ($file -eq 'packaging/Tests/LegacyAudio/AudioDeviceNotificationHub.cs') {
        'MonitoringChecks.Boundary.CreateNotificationEnumerator()'
    } else {
        'MonitoringChecks.Boundary.CreateEnumerator()'
    }
    $text = $text.Replace('new MMDeviceEnumeratorComObject()', $enumerator)
    $text = $text.Replace('Marshal.ReleaseComObject(', 'MonitoringChecks.Boundary.Release(')
    $name = [IO.Path]::GetFileName($file)
    [IO.File]::WriteAllText((Join-Path $OutputDirectory $name), $text, [Text.UTF8Encoding]::new($false))
    Write-Output $name
}
