using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json;

namespace SonicRoute.Native.Product;

internal readonly record struct AnalysisTarget(string Key, int Size = PluginAnalysis.Size, int Bands = 32, bool LogScale = false)
{
    internal static AnalysisTarget Parse(string key, JsonElement data, AnalysisTarget? previous = null)
    {
        int Read(string name, int fallback) => data.Get(name).ValueKind == JsonValueKind.Undefined
            ? fallback : data.Int(name);
        int size = Read("fftSize", previous?.Size ?? PluginAnalysis.Size);
        int bands = Read("bands", previous?.Bands ?? 32);
        bool logScale = previous?.LogScale ?? false;
        if (data.Get("scale") is { ValueKind: not JsonValueKind.Undefined } scaleEl)
        {
            PluginManifest.Check(scaleEl.ValueKind == JsonValueKind.String);
            string s = scaleEl.GetString()!;
            PluginManifest.Check(s is "linear" or "log");
            logScale = s == "log";
        }
        PluginManifest.Check(size is 512 or 1024 or 2048 or 4096 && bands >= 1 && bands <= Math.Min(size / 2, 512));
        return new(key, size, bands, logScale);
    }
}

internal sealed partial class PluginUi
{
    private static PluginAnalysis? _analysis;
    internal static bool AnalysisDirty;
    internal sealed record SubscriptionSnapshot(string[] Topics, string[] Targets, AnalysisTarget Profile,
        int Hz, bool Background, bool StereoMeter, string? TelemetryStream, bool JsonEvents);
    private volatile SubscriptionSnapshot _sub = new([], ["system"], new(""), 20, false, false, null, false);
    private AnalysisTarget Target(SubscriptionSnapshot sub, string key) =>
        sub.Topics.Contains("audio.fft") ? sub.Profile with { Key = key } : new(key);
    internal volatile bool InitialReading;
    internal static PluginAnalysis.Track? Analysis(AnalysisTarget key) => _analysis?.GetTrack(key);

    private readonly Dictionary<string, (string Key, PluginSink Sink, bool Background)> _taps = [];
    internal static Dictionary<string, PluginSink[]> SnapshotTaps()
    {
        var map = new Dictionary<string, List<PluginSink>>(StringComparer.Ordinal);
        foreach (var c in _clients ?? [])
        {
            if (!c.Online) continue;
            bool visible = c._views.Values.Any(v => v.Visible);
            foreach (var tap in c._taps.Values)
            {
                if (!tap.Background && !visible) continue;
                if (!map.TryGetValue(tap.Key, out var list)) map[tap.Key] = list = [];
                list.Add(tap.Sink);
            }
        }
        return map.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal);
    }

    internal static (string Key, string Kind) TapTarget(PluginManifest manifest, string value)
    {
        if (value == "default") return (value, "default");
        var key = PluginCapture.Key(value);
        PluginManifest.Check(key != "system");
        var kind = key[..key.IndexOf(':')];
        PluginManifest.Check(kind == "device" || kind == "capture" && manifest.Grants.Contains("audio.capture") ||
            kind is "app" or "group" && manifest.Grants.Contains("audio.apps"));
        return (key, kind);
    }

    private void Tap(PluginFrame f)
    {
        PluginManifest.Check(Has("audio.analysis") && f.Node != null &&
            slot.Manifest.Nodes.Any(n => n.Id == f.Node && n.Kind == "audio_sink"));
        if (string.IsNullOrEmpty(f.Value))
        {
            if (_taps.Remove(f.Node, out var old)) old.Sink.Dispose();
        }
        else
        {
            var (key, kind) = TapTarget(slot.Manifest, f.Value);
            bool background = f.Ui?.Flag("background") == true;
            PluginManifest.Check(!background || Has("audio.background"));
            string label = kind is "capture" or "device"
                ? PluginDisplay.ResolveDevice(key[(kind.Length + 1)..], slot.Host.Config, refresh: false) : key;
            var sink = new PluginSink(slot.Address(slot.Manifest.Nodes.First(n => n.Id == f.Node)), new(key, kind, label), allowInternal: true)
            {
                Raw = f.Ui?.Flag("raw") == true,
                ReportHealth = f.Ui?.Flag("health") == true
            };
            if (_taps.Remove(f.Node, out var old)) old.Sink.Dispose();
            _taps[f.Node] = (key, sink, background);
        }
        RefreshAnalysis();
        Send(new("reply", Id: f.Id, Ok: true));
    }

    internal static void RefreshAnalysis()
    {
        AnalysisDirty = false;
        Dictionary<AnalysisTarget, (bool Fft, int Hz)>? demand = null;
        bool telemetryDemand = false;
        int telemetryHz = 1;
        void Add(AnalysisTarget key, bool fft, int trackHz)
        {
            demand ??= [];
            if (demand.TryGetValue(key, out var cur))
                demand[key] = (fft || cur.Fft, Math.Max(cur.Hz, trackHz));
            else
                demand[key] = (fft, trackHz);
        }
        foreach (var client in _clients ?? [])
        {
            if (!client.Online || client.Host == null) continue;
            bool visible = false;
            foreach (var view in client._views.Values)
                if (view.Visible)
                {
                    visible = true;
                    foreach (var (key, fft) in view.Tree.AudioTargets) Add(key, fft, 60);
                }
            var sub = client._sub;
            bool spectrum = sub.Topics.Contains("audio.fft");
            if ((visible || sub.Background) && (spectrum || sub.Topics.Contains("audio.meter")))
            {
                foreach (string key in sub.Targets) Add(client.Target(sub, key), spectrum, sub.Hz);
            }
            if (visible && sub.Topics.Contains("dsp.telemetry") &&
                client.Slot.Instance(sub.TelemetryStream) is { HasTelemetry: true, Bypassed: false })
            {
                telemetryDemand = true;
                telemetryHz = Math.Max(telemetryHz, Math.Clamp(sub.Hz, 1, 60));
            }
        }
        var taps = SnapshotTaps();
        if (demand == null && !telemetryDemand && taps.Count == 0)
        {
            _analysis?.Dispose();
            _analysis = null;
            return;
        }
        var host = _clients!.First(c => c.Online && c.Host != null).Host;
        (_analysis ??= new PluginAnalysis(host)).Update(demand ?? [], taps, telemetryDemand ? telemetryHz : 0);
    }

    // Called from PluginAnalysis background worker: pushes pipe frames directly (Channel is thread-safe)
    // and returns whether any visible view with audio widgets needs a coalesced UI invalidation.
    internal static bool PublishAnalysisBackground(PluginAnalysis sender, long now)
    {
        bool needUiInvalidate = false;
        foreach (var c in _clients ?? [])
        {
            if (!c.Online) continue;
            var sub = c._sub;
            bool visible = c._hasVisibleView;
            if (!sub.Background && !visible) continue;
            if (visible && c._hasVisibleAudioWidgets) needUiInvalidate = true;
            if (visible && sub.Topics.Contains("dsp.telemetry") && c.Slot.Session is { Congested: false } &&
                c.Slot.Instance(sub.TelemetryStream) is { HasTelemetry: true, Bypassed: false } dsp)
            {
                if (now >= c._telemetryDue && Interlocked.CompareExchange(ref c._telemetryReading, 1, 0) == 0)
                {
                    c._telemetryDue = now + Math.Max(16, 1000 / Math.Clamp(sub.Hz, 1, 60));
                    string? stream = sub.TelemetryStream;
                    bool force = c._lastTelemetry == null;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            string raw = dsp.Readback(false, 0);
                            if (c.Online && !raw.StartsWith("error:", StringComparison.Ordinal) && (force || raw != c._lastTelemetry))
                            {
                                c._lastTelemetry = raw;
                                c.Send(new("event", Node: "dsp.telemetry", Stream: stream, Payload: JsonElement.Parse(raw)));
                            }
                        }
                        catch (Exception ex) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Telemetry", ex); }
                        finally { Volatile.Write(ref c._telemetryReading, 0); }
                    });
                }
            }
            var topics = sub.Topics;
            var targets = sub.Targets;
            if (!topics.Contains("audio.meter") && !topics.Contains("audio.fft") || targets.Length == 0 || c.Slot.Session is not { } channel) continue;
            if (now < c._due) continue;
            c._due = now + Math.Max(1, 1000 / sub.Hz);
            int n = targets.Length;
            bool wantMeter = topics.Contains("audio.meter");
            bool wantFft = topics.Contains("audio.fft");
            bool stereo = sub.StereoMeter;
            for (int i = 0; i < n && !channel.Congested; i++)
            {
                string key = targets[(int)(c._cursor++ % (uint)n)];
                if (sender.GetTrack(c.Target(sub, key)) is not { } track) continue;
                var snap = track.Snapshot;
                if (!sub.Background && !c.InitialReading && c._sent.GetValueOrDefault(key) == snap.Version) continue;
                c._sent[key] = snap.Version;
                string? context = key == "system" ? null : key;
                if (wantMeter) c.Send(sub.JsonEvents
                    ? track.MeterFrame(stereo)
                    : new("event", Node: "audio.meter", Value: stereo
                        ? $"{UiData.F(snap.Level)},{UiData.F(snap.LevelL)},{UiData.F(snap.LevelR)},{UiData.F(snap.Rms)}"
                        : UiData.F(snap.Level), Text: context));
                if (wantFft) c.Send(sub.JsonEvents
                    ? track.SpectrumFrame()
                    : new("event", Node: "audio.fft", Value: snap.GetSpectrum(), Text: context));
            }
            c.InitialReading = false;
        }
        return needUiInvalidate;
    }

    internal static void InvalidateAudioViewsOnSta(PluginAnalysis sender)
    {
        foreach (var c in _clients ?? [])
        {
            if (!c.Online) continue;
            foreach (var v in c._views.Values)
            {
                if (!v.Visible || v.Tree.AudioTargets.Count == 0) continue;
                foreach (var pair in v.Tree.AudioTargets)
                {
                    if (sender.GetTrack(pair.Key) is { } track && v.ConsumeAudioVersion(pair.Key, track.Snapshot.Version))
                    {
                        v.Invalidate();
                        break;
                    }
                }
            }
        }
    }

    internal volatile bool _hasVisibleView;
    internal volatile bool _hasVisibleAudioWidgets;
    internal void UpdateVisibilityFlags()
    {
        bool vis = false, audioVis = false;
        foreach (var v in _views.Values)
            if (v.Visible)
            {
                vis = true;
                if (v.Tree.Audio) audioVis = true;
            }
        _hasVisibleView = vis;
        _hasVisibleAudioWidgets = audioVis;
    }
}

// One background worker for all visible views and background audio subscriptions.
// Zero timers or threads exist when demand drops to zero. Each track runs at its own cadence,
// keeping FFT computation off the host UI STA thread.
internal sealed class PluginAnalysis : IDisposable
{
    internal const int Size = 512, MaxSize = 4096;

    internal sealed class FftPlan
    {
        internal readonly int N;
        internal readonly double[] Hann;
        internal readonly int[] BitRev;
        internal readonly Complex[] Twiddles;

        private FftPlan(int n)
        {
            N = n;
            Hann = new double[n];
            for (int i = 0; i < n; i++) Hann[i] = .5 - .5 * Math.Cos(2 * Math.PI * i / (n - 1));
            BitRev = new int[n];
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                BitRev[i] = j;
            }
            // Total twiddles across stages 2,4,8..n is n - 1; stage of size m starts at offset m/2 - 1.
            Twiddles = new Complex[n];
            for (int m = 2; m <= n; m <<= 1)
            {
                int half = m >> 1;
                int offset = half - 1;
                double angleStep = -2.0 * Math.PI / m;
                for (int k = 0; k < half; k++)
                    Twiddles[offset + k] = new Complex(Math.Cos(angleStep * k), Math.Sin(angleStep * k));
            }
        }

        private static readonly ConcurrentDictionary<int, FftPlan> Plans = new();
        internal static FftPlan For(int size) => Plans.GetOrAdd(size, static s => new FftPlan(s));
    }

    internal sealed class TrackSnapshot
    {
        internal readonly float Level, LevelL, LevelR, Rms;
        internal readonly float[] Bins;
        internal readonly long Version;
        private string? _spectrum;
        internal TrackSnapshot(float level, float levelL, float levelR, float rms, float[] bins, long version)
        {
            Level = level; LevelL = levelL; LevelR = levelR; Rms = rms; Bins = bins; Version = version;
        }
        internal string GetSpectrum() => _spectrum ??= string.Join(",", Bins.Select(UiData.F));
    }

    internal sealed class Track
    {
        internal readonly AnalysisTarget Target;
        internal string[] Inputs;
        internal readonly int Window;
        internal readonly bool LogScale;
        internal bool Fft, Changed;
        internal int PeriodMs = 50;
        internal long NextDueMs;
        internal long Version;
        private readonly float[] _workBins;
        private float[] _pubBins;
        internal volatile TrackSnapshot Snapshot;
        internal float Level => Snapshot.Level;
        internal float LevelL => Snapshot.LevelL;
        internal float LevelR => Snapshot.LevelR;
        internal float Rms => Snapshot.Rms;
        internal float[] Bins => Snapshot.Bins;
        internal string Spectrum => Snapshot.GetSpectrum();

        // Only the analysis worker produces frames. Each channel still owns its
        // send rate and backpressure. Never share stereo fields with mono clients.
        private PluginFrame? _meterFrame, _stereoFrame, _spectrumFrame;

        internal PluginFrame MeterFrame(bool stereo)
        {
            var snap = Snapshot;
            return stereo
                ? (_stereoFrame ??= new PluginEvent(Target.Key, Level: snap.Level,
                    LevelL: snap.LevelL, LevelR: snap.LevelR, Rms: snap.Rms).Frame("audio.meter"))
                : (_meterFrame ??= new PluginEvent(Target.Key, Level: snap.Level).Frame("audio.meter"));
        }

        internal PluginFrame SpectrumFrame() =>
            _spectrumFrame ??= new PluginEvent(Target.Key, Bins: Snapshot.Bins).Frame("audio.fft");

        internal Track(AnalysisTarget target)
        {
            Target = target;
            Inputs = [target.Key];
            Window = target.Size;
            LogScale = target.LogScale;
            _workBins = new float[target.Bands];
            _pubBins = new float[target.Bands];
            Snapshot = new(-1f, 0f, 0f, 0f, _pubBins, 0);
        }

        internal void Read(ReadOnlySpan<float> samples, Span<Complex> fft) =>
            ReadStereo(samples, samples, samples, fft);

        internal void ReadStereo(ReadOnlySpan<float> mono, ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<Complex> fft)
        {
            var plan = Fft ? FftPlan.For(Window) : null;
            float peakL = 0, peakR = 0, peakMono = 0;
            double sumSq = 0;
            for (int i = 0; i < Window; i++)
            {
                float l = left[i], r = right[i], m = mono[i];
                if (!float.IsFinite(l)) l = 0;
                if (!float.IsFinite(r)) r = 0;
                if (!float.IsFinite(m)) m = 0;
                float al = MathF.Abs(l), ar = MathF.Abs(r), am = MathF.Abs(m);
                if (al > peakL) peakL = al;
                if (ar > peakR) peakR = ar;
                if (am > peakMono) peakMono = am;
                sumSq += (double)l * l + (double)r * r;
            }
            peakL = MathF.Min(1f, peakL);
            peakR = MathF.Min(1f, peakR);
            float peak = MathF.Max(peakL, peakR);
            float rms = MathF.Min(1f, MathF.Sqrt((float)(sumSq / (2.0 * Window))));
            var prev = Snapshot;
            Changed = peak != prev.Level || peakL != prev.LevelL || peakR != prev.LevelR || MathF.Abs(rms - prev.Rms) > 0.0005f;
            if (Fft)
            {
                var hann = plan!.Hann;
                // Avoid pure out-of-phase (L = -R) mono cancellation killing the spectrum display.
                ReadOnlySpan<float> fftSrc = peakMono < peak * 0.05f && peakL > 0 ? left : mono;
                for (int i = 0; i < Window; i++)
                {
                    float s = fftSrc[i];
                    fft[i] = float.IsFinite(s) ? s * hann[i] : 0;
                }
                if (peak == 0) Array.Clear(_workBins);
                else Analyze(fft[..Window], _workBins, LogScale);
                if (!_workBins.AsSpan().SequenceEqual(prev.Bins))
                {
                    Changed = true;
                    // Double-buffer published bins so concurrent UI/pipe readers never see partial FFT writes.
                    var nextBins = new float[_workBins.Length];
                    _workBins.CopyTo(nextBins, 0);
                    _pubBins = nextBins;
                }
            }
            if (Changed)
            {
                _meterFrame = _stereoFrame = _spectrumFrame = null;
                Version++;
                Snapshot = new(peak, peakL, peakR, rms, _pubBins, Version);
            }
        }
    }

    private readonly ApplicationHost? _host;
    private readonly object _gate = new();
    private readonly Dictionary<AnalysisTarget, Track> _tracks = [];
    private volatile IReadOnlyDictionary<AnalysisTarget, Track> _trackSnapshot = new Dictionary<AnalysisTarget, Track>();
    private readonly Dictionary<string, PluginCapture> _streams = [];
    private Dictionary<string, PluginSink[]> _taps = [];
    private readonly Dictionary<string, PluginMix> _mixes = [];
    private (PluginMix Bus, PluginSink[] Sinks)[] _mixPlan = [];
    private readonly Func<Action, IDisposable> _watchDevices;
    private readonly Func<string?> _readDefault;
    private IDisposable? _deviceWatch;
    private string? _default;
    private int _defaultRequest;
    private bool _following;
    private Complex[] _fft = [];
    private float[] _scratch = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly AutoResetEvent _wake = new(false);
    private Task? _worker;
    internal bool WorkerStarted => _worker != null;
    internal (int Samples, int Fft) BufferLengths
    {
        get { lock (_gate) return (_scratch.Length, _fft.Length); }
    }
    private int _telemetryPeriodMs;
    private long _reconcile;
    private int _uiInvalidatePending;
    private volatile bool _disposed;

    internal PluginAnalysis(ApplicationHost? host, Func<Action, IDisposable>? watchDevices = null,
        Func<string?>? readDefault = null)
    {
        _host = host;
        _watchDevices = watchDevices ?? ProductAudio.WatchDevices;
        _readDefault = readDefault ?? (() => ProductAudio.DefaultEndpoint(Native.Audio.Flow.Render)?.Id);
    }

    private void WatchEndpoints(bool needed)
    {
        try
        {
            if (needed) _deviceWatch ??= _watchDevices(DeviceChanged);
            else Interlocked.Exchange(ref _deviceWatch, null)?.Dispose();
        }
        catch (Exception ex) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.EndpointWatch", ex); }
    }

    internal Track? GetTrack(AnalysisTarget key) => _trackSnapshot.GetValueOrDefault(key);

    internal void Update(Dictionary<AnalysisTarget, (bool Fft, int Hz)> demand, Dictionary<string, PluginSink[]> taps, int telemetryHz)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _taps = taps;
            bool follow = taps.ContainsKey("default");
            // Switching the default endpoint does not require a WM_DEVICECHANGE.
            // Subscribe before the first read, sharing the existing Core Audio hub.
            static bool Endpoint(string key) => key.StartsWith("device:", StringComparison.Ordinal) ||
                key.StartsWith("capture:", StringComparison.Ordinal);
            WatchEndpoints(follow || taps.Keys.Any(Endpoint) || demand.Keys.Any(k => Endpoint(k.Key)));
            if (follow && !_following) ResolveDefault();
            if (!follow) { ++_defaultRequest; _default = null; }
            _following = follow;
            _telemetryPeriodMs = telemetryHz > 0 ? Math.Max(16, 1000 / telemetryHz) : 0;
            int size = 0, window = 0;
            foreach (var old in _tracks.Keys.Except(demand.Keys).ToArray()) _tracks.Remove(old);
            foreach (var (key, spec) in demand)
            {
                if (!_tracks.TryGetValue(key, out var track)) _tracks[key] = track = new(key);
                track.Fft = spec.Fft;
                track.PeriodMs = Math.Max(4, 1000 / Math.Clamp(spec.Hz, 1, 240));
                window = Math.Max(window, key.Size);
                if (spec.Fft) size = Math.Max(size, key.Size);
            }
            // Reconfigure under the worker lock, never on a PCM callback.
            if (_scratch.Length != 3 * window) _scratch = window == 0 ? [] : new float[3 * window];
            if (_fft.Length != size) _fft = size == 0 ? [] : new Complex[size];
            _trackSnapshot = new Dictionary<AnalysisTarget, Track>(_tracks);
            ReconcileLocked();
            if (_tracks.Count != 0 || _telemetryPeriodMs > 0 || _mixes.Count != 0)
                _worker ??= Task.Factory.StartNew(WorkerLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    internal void DeviceChanged()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var stream in _streams.Values) stream.DeviceChanged();
            if (_following) ResolveDefault();
        }
    }

    private void ResolveDefault()
    {
        int request = ++_defaultRequest;
        _ = Task.Run(() =>
        {
            try
            {
                var id = _readDefault();
                lock (_gate)
                {
                    if (_disposed || request != _defaultRequest) return;
                    var target = id == null ? null : "device:" + id;
                    if (_default == target) return;
                    _default = target;
                    ReconcileLocked();
                }
            }
            catch (Exception ex) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Default", ex); }
        });
    }

    private void ReconcileLocked()
    {
        HashSet<string> requested = [];
        foreach (var (target, track) in _tracks)
        {
            string key = target.Key;
            if (key.StartsWith("group:", StringComparison.Ordinal) && _host != null)
                track.Inputs = _host.Audio.Groups.AnalysisMembers(key[6..]) ?? track.Inputs;
            foreach (string source in track.Inputs)
                if (!source.StartsWith("group:", StringComparison.Ordinal)) requested.Add(source);
        }
        var history = _taps.Count == 0 ? requested : new HashSet<string>(requested);
        foreach (string key in _mixes.Keys.Except(_taps.Keys).ToArray())
            if (_mixes.Remove(key, out var removed)) removed.Dispose();
        HashSet<string>? members = null;
        foreach (var (key, sinks) in _taps)
        {
            if (key == "default")
            {
                if (_default != null) requested.Add(_default);
                else foreach (var sink in sinks) sink.Report("offline", 0);
            }
            else if (key.StartsWith("group:", StringComparison.Ordinal))
            {
                if (!_mixes.TryGetValue(key, out var bus)) _mixes.Add(key, bus = new(key));
                bus.Members = _host?.Audio.Groups.AnalysisMembers(key[6..]) ?? bus.Members;
                (members ??= []).UnionWith(bus.Members);
                foreach (var sink in sinks) sink.Report(bus.Members.Length == 0 ? "offline" : "ready", 0);
            }
            else requested.Add(key);
        }
        if (members != null) requested.UnionWith(members);
        foreach (string key in _streams.Keys.Except(requested).ToArray())
            if (_streams.Remove(key, out var stream)) stream.Dispose();
        foreach (string key in requested)
            if (!_streams.ContainsKey(key)) _streams.Add(key, new(key, keepHistory: history.Contains(key)));
        foreach (var (key, stream) in _streams)
        {
            stream.KeepHistory = history.Contains(key);
            if (members?.Contains(key) == true) stream.MixInput ??= new();
            else stream.MixInput = null;
            var sinks = _taps.GetValueOrDefault(key) ?? [];
            if (key == _default && _taps.TryGetValue("default", out var follow))
                sinks = sinks.Length == 0 ? follow : [.. sinks, .. follow];
            stream.Taps = sinks;
            foreach (var sink in sinks) sink.Report(stream.Health, stream.Recoveries);
        }
        foreach (var bus in _mixes.Values)
            bus.Inputs = bus.Members.Select(id => _streams[id].MixInput!).ToArray();
        _mixPlan = _mixes.Select(pair => (pair.Value, _taps[pair.Key])).ToArray();
        PluginCapture.Attach(_streams);
    }

    private void WorkerLoop()
    {
        try
        {
            WaitHandle[] handles = [_stop.Token.WaitHandle, _wake];
            while (!_stop.IsCancellationRequested)
            {
                long now = Environment.TickCount64;
                int waitMs = 100;
                bool anyChanged = false;
                (PluginMix Bus, PluginSink[] Sinks)[] plan;
                lock (_gate)
                {
                    if (_disposed) break;
                    if (_tracks.Count == 0 && _telemetryPeriodMs == 0 && _mixes.Count == 0) waitMs = Timeout.Infinite;
                    if (now >= _reconcile)
                    {
                        _reconcile = now + 500;
                        if (_mixes.Count != 0 || _tracks.Keys.Any(k => k.Key.StartsWith("group:", StringComparison.Ordinal) || k.Key.StartsWith("plugin:", StringComparison.Ordinal)))
                            ReconcileLocked();
                    }
                    plan = _mixPlan;
                    if (_telemetryPeriodMs > 0) waitMs = Math.Min(waitMs, _telemetryPeriodMs);
                    foreach (var track in _tracks.Values)
                    {
                        if (now < track.NextDueMs)
                        {
                            waitMs = Math.Min(waitMs, (int)Math.Max(1, track.NextDueMs - now));
                            continue;
                        }
                        track.NextDueMs = now + track.PeriodMs;
                        waitMs = Math.Min(waitMs, track.PeriodMs);
                        var mono = _scratch.AsSpan(0, track.Window);
                        var left = _scratch.AsSpan(track.Window, track.Window);
                        var right = _scratch.AsSpan(2 * track.Window, track.Window);
                        mono.Clear(); left.Clear(); right.Clear();
                        foreach (string key in track.Inputs)
                            _streams.GetValueOrDefault(key)?.MixStereo(mono, left, right);
                        track.ReadStereo(mono, left, right, _fft);
                        if (track.Changed) anyChanged = true;
                    }
                }
                // Never execute third-party DSP under the analysis/owner lock.
                foreach (var (bus, sinks) in plan)
                {
                    if (bus.Inputs.Length == 0) continue;
                    bus.Pump(sinks, PluginMixInput.Now);
                    waitMs = Math.Min(waitMs, 10);
                }
                bool needUi = PluginUi.PublishAnalysisBackground(this, now);
                if (anyChanged && needUi && _host != null && Interlocked.CompareExchange(ref _uiInvalidatePending, 1, 0) == 0)
                {
                    if (!_host.TryPost(() =>
                    {
                        Volatile.Write(ref _uiInvalidatePending, 0);
                        if (!_disposed) PluginUi.InvalidateAudioViewsOnSta(this);
                    }))
                    {
                        Volatile.Write(ref _uiInvalidatePending, 0);
                    }
                }
                if (_stop.IsCancellationRequested) break;
                WaitHandle.WaitAny(handles, waitMs);
            }
        }
        finally
        {
            _wake.Dispose();
            _stop.Dispose();
        }
    }

    internal static void Analyze(Span<Complex> data, float[] bins, bool logScale = false)
    {
        int size = data.Length;
        var plan = FftPlan.For(size);
        var bitRev = plan.BitRev;
        for (int i = 1; i < size; i++)
        {
            int j = bitRev[i];
            if (i < j) (data[i], data[j]) = (data[j], data[i]);
        }
        var twiddles = plan.Twiddles;
        for (int n = 2; n <= size; n <<= 1)
        {
            int half = n >> 1;
            int twOffset = half - 1;
            for (int i = 0; i < size; i += n)
            {
                for (int k = 0; k < half; k++)
                {
                    var a = data[i + k];
                    var b = data[i + k + half] * twiddles[twOffset + k];
                    data[i + k] = a + b;
                    data[i + k + half] = a - b;
                }
            }
        }
        Array.Clear(bins);
        int halfSize = size / 2;
        if (!logScale)
        {
            for (int i = 1; i < halfSize; i++)
            {
                int band = i * bins.Length / halfSize;
                bins[band] = Math.Max(bins[band], (float)Math.Min(1, data[i].Magnitude * 4 / size));
            }
            return;
        }
        // Perceptual logarithmic band mapping across 20 Hz .. 24,000 Hz at 48 kHz sample rate.
        const double fMin = 20.0, fMax = 24000.0;
        double ratio = fMax / fMin;
        for (int b = 0; b < bins.Length; b++)
        {
            double f0 = fMin * Math.Pow(ratio, (double)b / bins.Length);
            double f1 = fMin * Math.Pow(ratio, (double)(b + 1) / bins.Length);
            int lo = Math.Clamp((int)Math.Floor(f0 * size / 48000.0), 1, halfSize - 1);
            int hi = Math.Clamp((int)Math.Ceiling(f1 * size / 48000.0), lo + 1, halfSize);
            float maxMag = 0;
            for (int i = lo; i < hi; i++)
            {
                float mag = (float)Math.Min(1, data[i].Magnitude * 4 / size);
                if (mag > maxMag) maxMag = mag;
            }
            bins[b] = maxMag;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
        if (_worker == null) { _wake.Dispose(); _stop.Dispose(); }
        else try { _worker.Wait(1000); } catch { }
        lock (_gate)
        {
            WatchEndpoints(false);
            foreach (var stream in _streams.Values) stream.Dispose();
            _streams.Clear();
            foreach (var bus in _mixes.Values) bus.Dispose();
            _mixes.Clear();
            _tracks.Clear();
            _scratch = [];
            _fft = [];
            _trackSnapshot = new Dictionary<AnalysisTarget, Track>();
        }
        PluginCapture.Attach(null);
    }
}
