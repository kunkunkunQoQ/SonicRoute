#if SONICROUTE_PHONE
using System.Buffers;
using System.Runtime.InteropServices;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Product;

// Receivers already deliver 48 kHz stereo. Tap before fan-out and copy only
// when an effect actually matches this source or a particular output.
internal sealed class PluginExternal : IPcmPlayer
{
    private static volatile Dictionary<string, PluginCapture>? _analysis;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentDictionary<uint, byte>> _dspStreams = new(StringComparer.Ordinal);
    internal static string SourceKey(AudioAppInfo app) => "ext:" +
        (app.ExternalPreferenceKey ?? app.Identity);
    internal static string AnalysisKey(string key) => key.Replace("%", "%25").Replace("\n", "%0A");

    internal static void Release(string key)
    {
        if (!_dspStreams.TryRemove(key, out var streams)) return;
        foreach (uint id in streams.Keys) PluginHost.ReleaseDspStream(id);
    }

    internal static void Attach(Dictionary<string, PluginCapture>? streams)
    {
        Dictionary<string, PluginCapture>? taps = null;
        if (streams != null)
            foreach (var (key, stream) in streams)
                if (key.StartsWith("ext:", StringComparison.Ordinal)) (taps ??= [])[key] = stream;
        _analysis = taps;
    }

    internal static float[]? Filter(ReadOnlySpan<float> samples, AudioGroups? groups, string key, string target, string? edge)
    {
        if (edge == null) _analysis?.GetValueOrDefault(target)?.Write(samples);
        if (PluginHost.Current?.Effects is not { Length: > 0 } effects) return null;
        if (edge == "") edge = AudioService.SystemDefaultDeviceId;
        string? group = groups?.EffectGroup(key);
        float[]? wet = null;
        uint streamId = (uint)HashCode.Combine(key, edge);
        foreach (var effect in effects)
        {
            if (!effect.Matches(key, group, edge)) continue;
            if (wet == null)
            {
                wet = ArrayPool<float>.Shared.Rent(samples.Length);
                samples.CopyTo(wet);
                var set = _dspStreams.GetOrAdd(key, static _ => new());
                if (!set.ContainsKey(streamId)) set.TryAdd(streamId, 0);
            }
            effect.Apply(wet.AsSpan(0, samples.Length), streamId);
        }
        return wet;
    }

    private static event Action? Changed;
    internal static void Refresh() => Changed?.Invoke();
    internal static IPcmPlayer? Create(AndroidPcmSource source, string? id) =>
        id != null && PluginHost.IsSink(id) ? new PluginExternal(source, id) : null;

    private readonly AndroidPcmSource _source;
    private readonly string _id;
    private readonly byte[] _buffer = new byte[PluginRing.Capacity * 8];
    private volatile PluginSink? _sink;
    private bool _playing, _disposed;

    private PluginExternal(AndroidPcmSource source, string id)
    {
        _source = source;
        _id = id;
        _sink = new(id, new PluginStreamMeta("external", "external"));
        Changed += Reconnect;
        if (_sink?.Online != true) Reconnect();
    }

    // Never reroute private audio to speakers during a plugin restart.
    private void Reconnect()
    {
        lock (this)
        {
            if (_disposed || _sink?.Online == true) return;
            _sink?.Dispose();
            _sink = null;
            if (!PluginHost.Available(_id)) return;
            try { _sink = new(_id, new PluginStreamMeta("external", "external")); }
            catch (Exception e) { ExceptionDiagnostics.RecordRateLimited("Plugins.External", e); }
        }
    }

    private bool WriteDry(ReadOnlySpan<float> samples)
    {
        if (_sink is not { Dry: true } dry) return false;
        dry.Write(samples);
        return true;
    }

    public void Play()
    {
        if (_playing) return;
        _playing = true;
        _source.DryOutput = WriteDry;
        _source.DataAvailable += Drain;
    }

    public void Stop()
    {
        if (!_playing) return;
        _playing = false;
        if (_source.DryOutput == WriteDry) _source.DryOutput = null;
        _source.DataAvailable -= Drain;
    }

    private void Drain()
    {
        int bytes = Math.Min(_buffer.Length, _source.BufferedSamples * sizeof(float));
        if (bytes == 0) return;
        _source.Read(_buffer, 0, bytes);
        _sink?.Write(MemoryMarshal.Cast<byte, float>(_buffer.AsSpan(0, bytes)));
    }

    public void Dispose()
    {
        Stop();
        Changed -= Reconnect;
        lock (this)
        {
            _disposed = true;
            _sink?.Dispose();
            _sink = null;
        }
    }
}
#endif
