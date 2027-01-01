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
    internal volatile bool KeepHistory = true;
    internal volatile PluginMixInput? MixInput;

    private void SetHealth(string state)
    {
        Health = state;
        foreach (var sink in Taps) sink.Report(state, Recoveries);
    }
    private volatile TaskCompletionSource? _deviceRetry;
    internal volatile string Health = "ready";
    internal int Recoveries;
    internal void DeviceChanged() => _deviceRetry?.TrySetResult();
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

    internal PluginCapture(string key, Action<CancellationToken>? capture = null)
    {
        _key = key;
        if (key.StartsWith("plugin:", StringComparison.Ordinal) || key.StartsWith("ext:", StringComparison.Ordinal)) return;
        Health = "starting";
        _stop = new();
        _ = SuperviseAsync(capture ?? Run, _stop.Token);

        void Run(CancellationToken token)
        {
            void Packet(CapturedPcm p)
            {
                if (Health != "ready") SetHealth("ready");
                if (p.Silent) return;
                var taps = Taps;
                foreach (var sink in taps) if (sink.Raw && sink.Online) sink.Write(p);
                if (MixInput is { } mix) mix.Push(p.Span, PluginMixInput.Now);
                if (PluginHost.Current?.Effects is { Length: > 0 } effects)
                    foreach (var dsp in effects)
                        if (dsp.Matches(key, null, null)) dsp.Apply(p.Samples.AsSpan(0, p.SampleCount), (uint)key.GetHashCode());
                foreach (var sink in taps) if (!sink.Raw && sink.Online) sink.Write(p);
                if (KeepHistory) WriteHistory(p.Span);
            }
            if (key.StartsWith("capture:", StringComparison.Ordinal))
                ProcessCapture.RunEndpoint(key[8..], token, Packet, Flow.Capture);
            else if (key.StartsWith("device:", StringComparison.Ordinal))
                ProcessCapture.RunEndpoint(key[7..], token, Packet);
            else
                ProcessCapture.Run(key == "system" ? (uint)Environment.ProcessId : uint.Parse(key.AsSpan(4)),
                    Guid.NewGuid(), token, Packet, null, excludeProcessTree: key == "system");
        }
    }

    // Never restart a process capture against a recycled PID. Endpoints keep
    // their subscribers and rings while the device disappears and comes back.
    private async Task SuperviseAsync(Action<CancellationToken> run, CancellationToken token)
    {
        bool endpoint = _key.StartsWith("device:", StringComparison.Ordinal) ||
            _key.StartsWith("capture:", StringComparison.Ordinal);
        int failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                long start = Environment.TickCount64;
                try
                {
                    await Task.Factory.StartNew(() => run(token), token, TaskCreationOptions.LongRunning,
                        TaskScheduler.Default).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception e) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Analysis", e); }
                if (token.IsCancellationRequested) break;
                if (!endpoint) { SetHealth("offline"); return; }
                if (Environment.TickCount64 - start >= 10000) failures = 0;
                // Arm the wakeup before reporting offline so immediate reconnects are not lost.
                var retry = ++failures > 2 ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                _deviceRetry = retry;
                SetHealth("offline");
                if (retry == null)
                    await Task.Delay(failures == 1 ? 350 : 1500, token).ConfigureAwait(false);
                else
                {
                    await retry.Task.WaitAsync(token).ConfigureAwait(false);
                    _deviceRetry = null;
                    failures = 0;
                }
                Interlocked.Increment(ref Recoveries);
                SetHealth("retrying");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _deviceRetry = null;
            _stop!.Dispose();
            PluginHost.ReleaseDspStream((uint)_key.GetHashCode());
        }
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
        if (MixInput is { } mix) mix.Push(pcm, PluginMixInput.Now);
        if (KeepHistory) WriteHistory(pcm);
    }

    private void WriteHistory(ReadOnlySpan<float> pcm)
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
        if (_stop == null) PluginHost.ReleaseDspStream((uint)_key.GetHashCode());
        try { _stop?.Cancel(); } catch (ObjectDisposedException) { }
    }
}
