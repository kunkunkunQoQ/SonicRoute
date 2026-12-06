namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost
{
    internal WindowsLink? Windows { get; private set; }

    private void StartWindowsLink()
    {
        Windows = new WindowsLink(DataDirectory, _audio, _config, ExternalAudioSettings);
        Windows.SourcesChanged += NotifyExternalAudioChanged;
        Windows.PairingRequested += OnWindowsPairingRequested;
        if (_audio.ExternalAudio is { } bridge) bridge.Windows = Windows;
        if (Windows.Enabled) _ = Task.Run(Windows.RestoreAsync);
    }

    private void OnWindowsPairingRequested()
    {
        TryPost(() =>
        {
            if (_disposed || Windows?.Pairing == null) return;
            EnsureMainShell().OpenWindowsConnection();
        });
    }

    private void StopWindowsLink()
    {
        if (Windows is not { } link) return;
        link.SourcesChanged -= NotifyExternalAudioChanged;
        link.PairingRequested -= OnWindowsPairingRequested;
        link.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Windows = null;
    }
}
