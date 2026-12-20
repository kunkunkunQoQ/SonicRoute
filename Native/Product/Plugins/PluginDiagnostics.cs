namespace SonicRoute.Native.Product;

internal sealed class PluginDiagnostics
{
    private readonly Queue<string> _entries = new();
    internal volatile string Latest = "";
    internal void Add(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        lock (_entries)
        {
            Latest = value[..Math.Min(512,value.Length)];
            if (_entries.Count >= 64) _entries.Dequeue();
            _entries.Enqueue($"{DateTime.Now:HH:mm:ss}  {Latest}");
        }
    }
    internal string Tail(int count = 64)
    {
        lock (_entries) return string.Join(Environment.NewLine, _entries.TakeLast(count));
    }

    internal static async Task ReadAsync(Stream errors, Action<string> log)
    {
        try
        {
            using var reader = new StreamReader(errors);
            char[] buffer = new char[1024];
            while (await reader.ReadAsync(buffer).ConfigureAwait(false) is > 0 and var n)
                foreach (var line in new string(buffer, 0, n).Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries))
                    log("stderr  " + line);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}

internal sealed partial class PluginSlot
{
    internal void LogFault(PluginDsp dsp, string id)
    {
        if (dsp.FaultReason is { } reason && Interlocked.Exchange(ref dsp.FaultLogged, 1) == 0)
            Log = id + " · " + L10n.T("Plugin.Bypass") + " · " + reason;
    }

    private FileSystemWatcher? _watch;
    private int _revision;
    internal void ToggleWatch()
    {
        State.WatchSource = !State.WatchSource;
        Save();
        StopWatching();
        if (Enabled) Watch();
    }

    private void StopWatching()
    {
        Interlocked.Increment(ref _revision);
        Interlocked.Exchange(ref _watch, null)?.Dispose();
    }

    private void Watch()
    {
        if (!State.WatchSource || State.SourceDirectory is not { } path || State.Tripped) return;
        try
        {
            PluginFiles.Safe(path);
            PluginManifest.Check(Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") && path != Path.GetPathRoot(path));
            var watcher = new FileSystemWatcher(path) { IncludeSubdirectories = true };
            _watch = watcher;
            watcher.Changed += Schedule;
            watcher.Created += Schedule;
            watcher.Deleted += Schedule;
            watcher.Renamed += Schedule;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { StopWatching(); Log = ex.Message; }
    }
    private async void Schedule(object sender, FileSystemEventArgs args)
    {
        int version = Interlocked.Increment(ref _revision);
        await Task.Delay(500).ConfigureAwait(false);
        if (version != Volatile.Read(ref _revision) || sender != _watch || State.SourceDirectory is not { } path) return;
        try { await Host.ReloadAsync(this, path).ConfigureAwait(false); }
        catch (Exception ex) { Log = ex.Message; }
    }
}
