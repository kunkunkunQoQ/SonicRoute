using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed unsafe partial class PluginDsp : IDisposable
{
    // Serialized host management owns module changes. Keep this list only
    // when a callback failed to drain, even if the settings page is closed.
    private static readonly object QuarantineGate = new();
    private static readonly HashSet<string> _quarantined = new(StringComparer.OrdinalIgnoreCase);
    internal static bool IsQuarantined(string path)
    {
        string full = Path.GetFullPath(path);
        lock (QuarantineGate) return _quarantined.Contains(full);
    }
    private static void Quarantine(string path)
    {
        lock (QuarantineGate) _quarantined.Add(path);
    }
    internal static bool IsCaptureTarget(string? target) =>
        target?.StartsWith("capture:", StringComparison.OrdinalIgnoreCase) == true;
    private static int _nextInstance;
    private readonly string _path;
    private nint _library;
    private readonly delegate* unmanaged[Cdecl]<float*, int, long, int> _process;
    private readonly delegate* unmanaged[Cdecl]<float*, int, long, int*, int, int> _processV2;
    private delegate* unmanaged[Cdecl]<long, void> _reset;
    private delegate* unmanaged[Cdecl]<long, void> _releaseStream;
    private delegate* unmanaged[Cdecl]<long, byte*, int, int> _telemetry;
    private delegate* unmanaged[Cdecl]<void> _shutdown;
    private readonly bool _isParent;
    internal bool HasTelemetry => _telemetry != null;
    private int _closed, _active, _bypass, _overruns;
    private long _last;
    private readonly long _instance;
    internal volatile string? FaultReason;
    internal int FaultLogged;
    internal int Order => _binding.Order;
    internal readonly int Latency;
    private sealed record Binding(string? Target, string? Edge, string? Group, bool Bypass, int Order, string? Device);
    private volatile Binding _binding = null!;
    internal void Bind(PluginState state)
    {
        var prior = _binding;
        var next = new Binding(state.Target, state.Edge,
            state.Target?.StartsWith("group:", StringComparison.OrdinalIgnoreCase) == true ? state.Target[6..] : null, state.DspBypass, state.DspOrder,
            state.Target?.StartsWith("device:", StringComparison.OrdinalIgnoreCase) == true ? state.Target[7..] : null);
        _binding = next;
        if (prior != null && (prior.Target != next.Target || prior.Edge != next.Edge || !prior.Bypass && next.Bypass))
            Reset();
    }
    private long _frames;
    internal long Frames => Interlocked.Read(ref _frames);
    internal bool Bypassed => Volatile.Read(ref _bypass) != 0;
    internal double LastMs => Interlocked.Read(ref _last) * 1000d / Stopwatch.Frequency;

    internal PluginDsp(string path, PluginState state, PluginDsp? parent = null, string? instance = null,
        string? packageDirectory = null, string? dataDirectory = null)
    {
        _isParent = parent == null;
        _path = Path.GetFullPath(path);
        if (IsQuarantined(_path))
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
            if (parent != null)
            {
                uint seq = (uint)Interlocked.Increment(ref _nextInstance);
                if (seq == 0) seq = (uint)Interlocked.Increment(ref _nextInstance);
                _instance = (long)seq << 32;
                Latency = parent.Latency;
                Fields = parent.Fields;
                _curve = parent._curve;
                _reset = parent._reset;
                _releaseStream = parent._releaseStream;
                _telemetry = parent._telemetry;
                Publish(state.Parameters);
                return;
            }
            if (NativeLibrary.TryGetExport(_library, "sr_set_paths_v1", out var setPathsAddr))
            {
                var setPaths = (delegate* unmanaged[Cdecl]<byte*, int, byte*, int, void>)setPathsAddr;
                byte[] pkgBytes = System.Text.Encoding.UTF8.GetBytes(packageDirectory ?? Path.GetDirectoryName(_path) ?? "");
                byte[] dataBytes = System.Text.Encoding.UTF8.GetBytes(dataDirectory ?? "");
                fixed (byte* pPkg = pkgBytes)
                fixed (byte* pData = dataBytes)
                    setPaths(pPkg, pkgBytes.Length, pData, dataBytes.Length);
            }
            var init = (delegate* unmanaged[Cdecl]<byte*, int, int>)NativeLibrary.GetExport(_library, "sr_init_v1");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state.Settings, PluginJson.Default.DictionaryStringString);
            fixed (byte* settings = bytes) Latency = init(settings, bytes.Length);
            PluginManifest.Check(Latency is >= 0 and <= 48000);
            if (NativeLibrary.TryGetExport(_library, "sr_reset_v1", out var reset))
                _reset = (delegate* unmanaged[Cdecl]<long, void>)reset;
            if (NativeLibrary.TryGetExport(_library, "sr_release_stream_v1", out var releaseStream))
                _releaseStream = (delegate* unmanaged[Cdecl]<long, void>)releaseStream;
            if (NativeLibrary.TryGetExport(_library, "sr_telemetry_v1", out var telemetry))
                _telemetry = (delegate* unmanaged[Cdecl]<long, byte*, int, int>)telemetry;
            if (NativeLibrary.TryGetExport(_library, "sr_shutdown_v1", out var shutdown))
                _shutdown = (delegate* unmanaged[Cdecl]<void>)shutdown;
            InitializeControls(state);
        }
        catch { Dispose(); throw; }
    }

    internal bool Matches(string? key, string? group, string? edge)
    {
        var b = _binding;
        return !Bypassed && !b.Bypass && b.Target != null &&
            (b.Device != null && edge != null && string.Equals(b.Device, edge, StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(b.Target, key, StringComparison.OrdinalIgnoreCase) || group != null && (b.Group == group || b.Target == group)) &&
            string.Equals(b.Edge, edge, StringComparison.OrdinalIgnoreCase));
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
            stream = (stream & 0xFFFF_FFFFL) ^ _instance;
            var baseline = _values;
            var envelopes = _envelopes;
            Span<int> values = envelopes.Length == 0 ? baseline : stackalloc int[baseline.Length];
            if (envelopes.Length != 0) baseline.CopyTo(values);
            long start = Stopwatch.GetTimestamp();
            int samples = audio.Length;
            while (!audio.IsEmpty)
            {
                var block = new Span<float>(aligned, Math.Min(maxSamples, audio.Length));
                audio[..block.Length].CopyTo(block);
                long before = Stopwatch.GetTimestamp();
                foreach (var lane in envelopes) values[lane.Index] = lane.Evaluate(before);
                int result;
                fixed (int* parameters = values)
                    result = _processV2 == null ? _process(aligned, block.Length / 2, stream)
                        : _processV2(aligned, block.Length / 2, stream, parameters, values.Length);
                long elapsed = Stopwatch.GetTimestamp() - before;
                bool invalid = block.ContainsAnyExceptInRange(float.MinValue, float.MaxValue);
                long softDeadline = Math.Max(Stopwatch.Frequency / 1000, block.Length * Stopwatch.Frequency / 192000);
                long hardDeadline = Math.Max(Stopwatch.Frequency * 15 / 1000, block.Length * Stopwatch.Frequency / 48000);
                if (result != 0 || invalid || elapsed > hardDeadline)
                {
                    FaultReason = result != 0 ? "process_error" : invalid ? "non_finite" : "deadline";
                    Volatile.Write(ref _bypass, 1);
                    break;
                }
                if (elapsed > softDeadline)
                {
                    // Single OS scheduling jitter drops wet audio for this block without killing the DSP;
                    // 3 consecutive soft overruns trigger persistent fault bypass.
                    if (Interlocked.Increment(ref _overruns) >= 3)
                    {
                        FaultReason = "deadline";
                        Volatile.Write(ref _bypass, 1);
                    }
                    break;
                }
                if (Volatile.Read(ref _overruns) != 0) Volatile.Write(ref _overruns, 0);
                block.CopyTo(audio);
                audio = audio[block.Length..];
            }
            Interlocked.Exchange(ref _last, Stopwatch.GetTimestamp() - start);
            Interlocked.Add(ref _frames, (samples - audio.Length) / 2);
        }
        catch (Exception) { FaultReason = "exception"; Volatile.Write(ref _bypass, 1); }
        finally { Interlocked.Decrement(ref _active); }
    }

    internal void Reset()
    {
        Volatile.Write(ref _overruns, 0);
        if (_reset == null || !Enter()) return;
        try { _reset(_instance); }
        catch (Exception) { FaultReason = "exception"; Volatile.Write(ref _bypass, 1); }
        finally { Interlocked.Decrement(ref _active); }
    }

    internal void ReleaseStream(long stream)
    {
        if (_releaseStream == null || !Enter()) return;
        try { _releaseStream((stream & 0xFFFF_FFFFL) ^ _instance); }
        catch (Exception) { FaultReason = "exception"; Volatile.Write(ref _bypass, 1); }
        finally { Interlocked.Decrement(ref _active); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        // Never unload code or run sr_shutdown_v1 beneath an active native call (including a quarantined sibling instance).
        if (!SpinWait.SpinUntil(() => Volatile.Read(ref _active) == 0, 500))
        {
            // Also prevent clean shutdown from reauthorizing a stalled DLL.
            Volatile.Write(ref _bypass, 1);
            FaultReason = "drain_timeout";
            Quarantine(_path);
            return;
        }
        if (IsQuarantined(_path))
        {
            Volatile.Write(ref _bypass, 1);
            return;
        }
        if (_isParent && _shutdown != null)
        {
            try { _shutdown(); }
            catch (Exception e) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.DspShutdown", e); }
        }
        if (Interlocked.Exchange(ref _library, 0) is var handle && handle != 0) NativeLibrary.Free(handle);
    }
}
