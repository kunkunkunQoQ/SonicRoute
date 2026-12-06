using Windows.Media.Audio;
using System.Runtime.Versioning;

namespace SonicRoute.StoreInterop;

[SupportedOSPlatform("windows10.0.19041")]
public sealed class BluetoothPlayback : IDisposable
{
    private readonly AudioPlaybackConnection _connection;
    private readonly Action _changed;

    public static BluetoothPlayback? TryCreate(string id, Action changed)
    {
        var connection = AudioPlaybackConnection.TryCreateFromId(id);
        if (connection == null) return null;
        try { return new(connection, changed); }
        catch { connection.Dispose(); throw; }
    }

    private BluetoothPlayback(AudioPlaybackConnection connection, Action changed)
    {
        _connection = connection;
        _changed = changed;
        _connection.StateChanged += OnStateChanged;
    }

    public bool IsOpen => _connection.State == AudioPlaybackConnectionState.Opened;

    public Task StartAsync(CancellationToken token) => _connection.StartAsync().AsTask(token);

    public async Task<bool> OpenAsync(CancellationToken token)
    {
        var result = await _connection.OpenAsync().AsTask(token).ConfigureAwait(false);
        if (result.Status == AudioPlaybackConnectionOpenResultStatus.RequestTimedOut) return false;
        if (result.Status == AudioPlaybackConnectionOpenResultStatus.Success) return true;
        throw new InvalidOperationException($"AudioPlaybackConnection.OpenAsync: {result.Status}", result.ExtendedError);
    }

    private void OnStateChanged(AudioPlaybackConnection sender, object args) => _changed();

    public void Dispose()
    {
        try { _connection.StateChanged -= OnStateChanged; }
        finally { _connection.Dispose(); }
    }
}

