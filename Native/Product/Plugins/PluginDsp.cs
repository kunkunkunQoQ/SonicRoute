using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed unsafe partial class PluginDsp : IDisposable
{
    // Serialized host management owns module changes. Keep this list only
    // when a callback failed to drain, even if the settings page is closed.
    private static volatile string[]? _quarantined;
    private readonly string _path;
    private nint _library;
    private readonly delegate* unmanaged[Cdecl]<float*, int, long, int> _process;
    private readonly delegate* unmanaged[Cdecl]<float*, int, long, int*, int, int> _processV2;
    private int _closed, _active, _bypass;
    private long _last;
    internal readonly int Latency;
    private sealed record Binding(string? Target, string? Edge, string? Group, bool Bypass);
    private volatile Binding _binding = null!;
    internal void Bind(PluginState state) => _binding = new(state.Target, state.Edge,
        state.Target?.StartsWith("group:", StringComparison.Ordinal) == true ? state.Target[6..] : null, state.DspBypass);
    private long _frames;
    internal long Frames => Interlocked.Read(ref _frames);
    internal bool Bypassed => Volatile.Read(ref _bypass) != 0;
    internal double LastMs => Interlocked.Read(ref _last) * 1000d / Stopwatch.Frequency;

    internal PluginDsp(string path, PluginState state)
    {
        _path = Path.GetFullPath(path);
        if (_quarantined?.Contains(_path, StringComparer.OrdinalIgnoreCase) == true)
            throw new IOException(L10n.T("Plugin.Quarantined"));
        Bind(state);
        _library = NativeLibrary.Load(_path, typeof(PluginDsp).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        try
        {
            if (NativeLibrary.TryGetExport(_library, "sr_process_v2", out var process))
                _processV2 = (delegate* unmanaged[Cdecl]<float*, int, long, int*, int, int>)process;
            else
                _process = (delegate* unmanaged[Cdecl]<float*, int, long, int>)NativeLibrary.GetExport(_library, "sr_process_v1");
            var init = (delegate* unmanaged[Cdecl]<byte*, int, int>)NativeLibrary.GetExport(_library, "sr_init_v1");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state.Settings, PluginJson.Default.DictionaryStringString);
            fixed (byte* settings = bytes) Latency = init(settings, bytes.Length);
            PluginManifest.Check(Latency is >= 0 and <= 48000);
            InitializeControls(state);
        }
        catch { Dispose(); throw; }
    }

    internal bool Matches(string? key, string? group, string? edge)
    {
        var b = _binding;
        return !Bypassed && !b.Bypass && b.Target != null &&
            (string.Equals(b.Target, key, StringComparison.OrdinalIgnoreCase) || group != null && (b.Group == group || b.Target == group)) &&
            string.Equals(b.Edge, edge, StringComparison.OrdinalIgnoreCase);
    }

    private bool Enter()
    {
        if (Bypassed || Volatile.Read(ref _closed) != 0) return false;
        Interlocked.Increment(ref _active);
        if (Volatile.Read(ref _closed) == 0) return true;
        Interlocked.Decrement(ref _active);
        return false;
    }

    // Stack storage is private to this stream, even when several captures share
    // a DLL. Publish wet samples only after the complete block passes validation.
    [System.Runtime.CompilerServices.SkipLocalsInit]
    internal void Apply(Span<float> audio, long stream)
    {
        if (audio.IsEmpty || (audio.Length & 1) != 0 || _binding.Bypass || !Enter()) return;
        try
        {
            const int maxSamples = 2048;
            float* raw = stackalloc float[Math.Min(audio.Length, maxSamples) + 15];
            float* aligned = (float*)(((nuint)raw + 63) & ~(nuint)63);
            var values = _values;
            long start = Stopwatch.GetTimestamp();
            int samples = audio.Length;
            while (!audio.IsEmpty)
            {
                var block = new Span<float>(aligned, Math.Min(maxSamples, audio.Length));
                audio[..block.Length].CopyTo(block);
                long before = Stopwatch.GetTimestamp();
                int result;
                fixed (int* parameters = values)
                    result = _processV2 == null ? _process(aligned, block.Length / 2, stream)
                        : _processV2(aligned, block.Length / 2, stream, parameters, values.Length);
                long elapsed = Stopwatch.GetTimestamp() - before;
                if (result != 0 || elapsed > Math.Max(Stopwatch.Frequency / 1000, block.Length * Stopwatch.Frequency / 192000)
                    || block.ContainsAnyExceptInRange(float.MinValue, float.MaxValue))
                {
                    Volatile.Write(ref _bypass, 1);
                    break;
                }
                block.CopyTo(audio);
                audio = audio[block.Length..];
            }
            Interlocked.Exchange(ref _last, Stopwatch.GetTimestamp() - start);
            Interlocked.Add(ref _frames, (samples - audio.Length) / 2);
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
