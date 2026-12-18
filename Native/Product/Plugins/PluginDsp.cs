using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed unsafe class PluginDsp : IDisposable
{
    // Serialized host management owns module changes. Keep this list only
    // when a callback failed to drain, even if the settings page is closed.
    private static volatile string[]? _quarantined;
    private readonly string _path;
    private nint _library;
    private readonly delegate* unmanaged[Cdecl]<float*, int, long, int> _process;
    private int _closed, _active, _bypass;
    private long _last;
    internal readonly int Latency;
    internal readonly string? Target, Edge;
    private readonly string? _groupId;
    internal bool Bypassed => Volatile.Read(ref _bypass) != 0;
    internal double LastMs => Interlocked.Read(ref _last) * 1000d / Stopwatch.Frequency;

    internal PluginDsp(string path, PluginState state)
    {
        _path = Path.GetFullPath(path);
        if (_quarantined?.Contains(_path, StringComparer.OrdinalIgnoreCase) == true)
            throw new IOException(L10n.T("Plugin.Quarantined"));
        Target = state.Target;
        Edge = state.Edge;
        if (Target?.StartsWith("group:", StringComparison.Ordinal) == true) _groupId = Target[6..];
        _library = NativeLibrary.Load(_path, typeof(PluginDsp).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        try
        {
            _process = (delegate* unmanaged[Cdecl]<float*, int, long, int>)NativeLibrary.GetExport(_library, "sr_process_v1");
            var init = (delegate* unmanaged[Cdecl]<byte*, int, int>)NativeLibrary.GetExport(_library, "sr_init_v1");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state.Settings, PluginJson.Default.DictionaryStringString);
            fixed (byte* settings = bytes) Latency = init(settings, bytes.Length);
            PluginManifest.Check(Latency is >= 0 and <= 48000);
        }
        catch { Dispose(); throw; }
    }

    internal bool Matches(string? key, string? group, string? edge) => !Bypassed && Target != null &&
        (string.Equals(Target, key, StringComparison.OrdinalIgnoreCase) || group != null && (_groupId == group || Target == group)) &&
        string.Equals(Edge, edge, StringComparison.OrdinalIgnoreCase);

    internal void Apply(Span<float> audio, long stream)
    {
        if (Bypassed || Volatile.Read(ref _closed) != 0) return;
        Interlocked.Increment(ref _active);
        try
        {
            if (Volatile.Read(ref _closed) != 0) return;
            long start = Stopwatch.GetTimestamp();
            int result;
            fixed (float* p = audio) result = _process(p, audio.Length / 2, stream);
            long elapsed = Stopwatch.GetTimestamp() - start;
            Interlocked.Exchange(ref _last, elapsed);
            // A nonzero return promises unchanged input. A native fault cannot
            // be caught safely here. Bypass subsequent packets after overruns.
            if (result != 0 || elapsed > Math.Max(Stopwatch.Frequency / 1000, audio.Length * Stopwatch.Frequency / 192000))
                Volatile.Write(ref _bypass, 1);
            for (int i = 0; i < audio.Length; i++)
                if (!float.IsFinite(audio[i])) { audio[i] = 0; Volatile.Write(ref _bypass, 1); }
        }
        catch (Exception) { Volatile.Write(ref _bypass, 1); }
        finally { Interlocked.Decrement(ref _active); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        // Never unload code beneath a native call; quarantine a hung module.
        if (!SpinWait.SpinUntil(() => Volatile.Read(ref _active) == 0, 500))
        {
            // Also prevent clean shutdown from reauthorizing a stalled DLL.
            Volatile.Write(ref _bypass, 1);
            _quarantined = [.. _quarantined ?? [], _path];
            return;
        }
        if (Interlocked.Exchange(ref _library, 0) is var handle && handle != 0) NativeLibrary.Free(handle);
    }
}
