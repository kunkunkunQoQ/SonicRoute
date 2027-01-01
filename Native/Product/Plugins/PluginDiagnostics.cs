using System.Runtime.InteropServices;
using System.Text;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginDiagnostics
{
    private const int Capacity = 256, LineChars = 65536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
    private readonly Queue<string> _entries = new();
    private int _chars;
    internal volatile string Latest = "";
    internal void ClearLatest()
    {
        lock (_entries) Latest = "";
    }
    internal void Add(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        lock (_entries)
        {
            Latest = value.Length <= LineChars ? value : value[..LineChars] + "…";
            var line = $"{DateTime.Now:HH:mm:ss}  {Latest}";
            while (_entries.Count >= Capacity || _chars + line.Length > 2 * 1024 * 1024)
                _chars -= _entries.Dequeue().Length;
            _entries.Enqueue(line);
            _chars += line.Length;
        }
    }
    internal string Tail(int count = Capacity, int preview = int.MaxValue)
    {
        lock (_entries) return string.Join(Environment.NewLine, _entries.TakeLast(count)
            .Select(line => line.Length > preview ? line[..preview] + "…" : line));
    }

    internal static async Task ReadAsync(Stream errors, Action<string> log, bool fallbackAnsi = false)
    {
        using (errors)
        try
        {
            byte[] buffer = new byte[4096];
            using var line = new MemoryStream(256);
            void Flush()
            {
                if (line.Length == 0) return;
                var span = line.GetBuffer().AsSpan(0, (int)line.Length);
                if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) span = span[3..];
                string text = DecodeLine(span, fallbackAnsi);
                if (text.Length > 0) log("stderr  " + text);
                line.SetLength(0);
            }
            while (await errors.ReadAsync(buffer).ConfigureAwait(false) is > 0 and var n)
                for (int i = 0; i < n; i++)
                {
                    byte b = buffer[i];
                    if (b is (byte)'\r' or (byte)'\n') Flush();
                    else
                    {
                        line.WriteByte(b);
                        if (line.Length >= LineChars * 2) Flush();
                    }
                }
            Flush();
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static string DecodeLine(ReadOnlySpan<byte> bytes, bool fallbackAnsi)
    {
        if (bytes.IsEmpty) return "";
        if (!fallbackAnsi) return Encoding.UTF8.GetString(bytes);
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return DecodeAnsi(bytes); }
    }

    private static unsafe string DecodeAnsi(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* src = bytes)
        {
            int chars = MultiByteToWideChar(0 /*CP_ACP*/, 0, src, bytes.Length, null, 0);
            if (chars <= 0) return Encoding.UTF8.GetString(bytes);
            char[] dst = new char[chars];
            fixed (char* pDst = dst)
                MultiByteToWideChar(0, 0, src, bytes.Length, pDst, chars);
            return new string(dst);
        }
    }

    [LibraryImport("kernel32")]
    private static unsafe partial int MultiByteToWideChar(uint codePage, uint flags, byte* src, int srcBytes, char* dst, int dstChars);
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
    internal void ToggleLock()
    {
        lock (State)
        {
            Files.LockVersion(Manifest.Id, !State.VersionLocked);
            State.VersionLocked = !State.VersionLocked;
        }
        StopWatching();
        if (Enabled) Watch();
    }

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
        if (State.VersionLocked || !State.WatchSource || State.SourceDirectory is not { } path || State.Tripped) return;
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
        if (PluginFiles.IsIgnoredDevPath(args.Name)) return;
        int version = Interlocked.Increment(ref _revision);
        await Task.Delay(500).ConfigureAwait(false);
        if (version != Volatile.Read(ref _revision) || sender != _watch || State.SourceDirectory is not { } path) return;
        try { await Host.ReloadAsync(this, path).ConfigureAwait(false); }
        catch (Exception ex) { Log = ex.Message; }
    }
}
