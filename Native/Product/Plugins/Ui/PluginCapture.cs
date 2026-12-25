using SonicRoute.Native.Audio;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Product;

// Single producer per PCM history. A busy writer never waits for analysis.
internal sealed class PluginCapture : IDisposable
{
    private const int Size = PluginAnalysis.MaxSize;
    private readonly string _key;
    private readonly float[] _stereo = new float[Size * 2];
    private readonly CancellationTokenSource? _stop;
    internal volatile PluginSink[] Taps = [];
    private long _last;
    private int _cursor;
    internal static string? Target(AudioAppInfo app)
    {
        if (!app.IsExternal) return "app:" + app.ProcessId;
        if (PluginHost.IsSource(app)) return app.ExternalSourceId;
#if SONICROUTE_PHONE
        return PluginExternal.AnalysisKey(PluginExternal.SourceKey(app));
#else
        return null;
#endif
    }

    internal static string Key(string value)
    {
        if (value == "system") return value;
        PluginManifest.Check(value.Length <= 512 && !value.Any(char.IsControl));
        if (value.StartsWith("windows:", StringComparison.Ordinal)) value = "app:" + value[8..];
#if SONICROUTE_PHONE
        if (value.StartsWith("ext:", StringComparison.Ordinal) && value.Length > 4) return value;
#endif
        if (value.StartsWith("app:", StringComparison.Ordinal) && int.TryParse(value.AsSpan(4), out int pid) && pid > 0)
            return "app:" + pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        PluginManifest.Check(value.StartsWith("capture:", StringComparison.Ordinal) && value.Length > 8 ||
            value.StartsWith("device:", StringComparison.Ordinal) && value.Length > 7 ||
            value.StartsWith("group:", StringComparison.Ordinal) && value.Length > 6 ||
            value.StartsWith("plugin:", StringComparison.Ordinal) && value.Length > 7);
        return value;
    }

    internal PluginCapture(string key)
    {
        _key = key;
        if (key.StartsWith("plugin:", StringComparison.Ordinal) || key.StartsWith("ext:", StringComparison.Ordinal)) return;
        _stop = new();
        var token = _stop.Token;
        _ = Task.Factory.StartNew(() =>
        {
            void Packet(CapturedPcm p)
            {
                if (p.Silent) return;
                if (PluginHost.Current?.Effects is { Length: > 0 } effects)
                    foreach (var dsp in effects)
                        if (dsp.Matches(key, null, null)) dsp.Apply(p.Samples.AsSpan(0, p.SampleCount), (uint)key.GetHashCode());
                foreach (var sink in Taps) if (sink.Online) sink.Write(p);
                Write(p.Span);
            }
            try
            {
                if (key.StartsWith("capture:", StringComparison.Ordinal))
                    ProcessCapture.RunEndpoint(key[8..], token, Packet, Flow.Capture);
                else if (key.StartsWith("device:", StringComparison.Ordinal))
                    ProcessCapture.RunEndpoint(key[7..], token, Packet);
                else
                    ProcessCapture.Run(key == "system" ? (uint)Environment.ProcessId : uint.Parse(key.AsSpan(4)),
                        Guid.NewGuid(), token, Packet, null, excludeProcessTree: key == "system");
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Analysis", e); }
            finally { _stop.Dispose(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal static void Attach(Dictionary<string, PluginCapture>? streams)
    {
#if SONICROUTE_PHONE
        PluginExternal.Attach(streams);
#endif
        if (PluginHost.Current is { } host)
            foreach (var source in host.Sources) source.Analysis = streams?.GetValueOrDefault(source.Id);
    }

    internal void Write(ReadOnlySpan<float> pcm)
    {
        long now = Environment.TickCount64;
        if (now - _last > 110 && pcm.Length < Size * 2) Array.Clear(_stereo);
        int cursor = _cursor;
        for (int i = Math.Max(0, pcm.Length - 2 * Size); i + 1 < pcm.Length; i += 2)
        {
            int idx = (cursor++ & (Size - 1)) * 2;
            _stereo[idx] = pcm[i];
            _stereo[idx + 1] = pcm[i + 1];
        }
        Volatile.Write(ref _cursor, cursor);
        Volatile.Write(ref _last, now);
    }

    internal void Mix(Span<float> destination)
    {
        if (Environment.TickCount64 - Volatile.Read(ref _last) > 110) return;
        int start = Volatile.Read(ref _cursor) - destination.Length;
        for (int i = 0; i < destination.Length; i++)
        {
            int idx = ((start + i) & (Size - 1)) * 2;
            destination[i] += (_stereo[idx] + _stereo[idx + 1]) * .5f;
        }
    }

    internal void MixStereo(Span<float> mono, Span<float> left, Span<float> right)
    {
        if (Environment.TickCount64 - Volatile.Read(ref _last) > 110) return;
        int start = Volatile.Read(ref _cursor) - mono.Length;
        for (int i = 0; i < mono.Length; i++)
        {
            int idx = ((start + i) & (Size - 1)) * 2;
            float l = _stereo[idx], r = _stereo[idx + 1];
            left[i] += l;
            right[i] += r;
            mono[i] += (l + r) * .5f;
        }
    }

    public void Dispose()
    {
        PluginHost.ReleaseDspStream((uint)_key.GetHashCode());
        try { _stop?.Cancel(); } catch (ObjectDisposedException) { }
    }
}
