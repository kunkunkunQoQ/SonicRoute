using System.Numerics;
using System.Text.Json;

namespace SonicRoute.Native.Product;

internal readonly record struct AnalysisTarget(string Key, int Size = PluginAnalysis.Size, int Bands = 32)
{
    internal static AnalysisTarget Parse(string key, JsonElement data, AnalysisTarget? previous = null)
    {
        int Read(string name, int fallback) => data.Get(name).ValueKind == JsonValueKind.Undefined
            ? fallback : data.Int(name);
        int size = Read("fftSize", previous?.Size ?? PluginAnalysis.Size);
        int bands = Read("bands", previous?.Bands ?? 32);
        PluginManifest.Check(size is 512 or 1024 or 2048 or 4096 && bands >= 1 && bands <= Math.Min(size / 2, 512));
        return new(key, size, bands);
    }
}

internal sealed partial class PluginUi
{
    private static PluginAnalysis? _analysis;
    internal static bool AnalysisDirty;
    private string[] _targets = ["system"];
    private AnalysisTarget _profile = new("");
    private AnalysisTarget Target(string key) => _topics.Contains("audio.fft") ? _profile with { Key = key } : new(key);
    internal bool InitialReading;
    internal static PluginAnalysis.Track? Analysis(AnalysisTarget key) => _analysis?.Tracks.GetValueOrDefault(key);

    private readonly Dictionary<string,(string Key, PluginSink Sink, bool Background)> _taps = [];
    internal static PluginSink[] Taps(string key) => (_clients ?? []).Where(c => c.Online).SelectMany(c => c._taps.Values
        .Where(t => t.Key == key && (t.Background || c._views.Values.Any(v => v.Visible))).Select(t => t.Sink)).ToArray();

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
            var key = PluginCapture.Key(f.Value);
            bool background = f.Ui?.Flag("background") == true;
            PluginManifest.Check((key.StartsWith("device:", StringComparison.Ordinal) ||
                key.StartsWith("capture:", StringComparison.Ordinal) && Has("audio.capture")) &&
                (!background || Has("audio.background")));
            string kind = key.StartsWith("capture:", StringComparison.Ordinal) ? "capture" : "device";
            string rawId = key[(kind.Length + 1)..];
            string label = PluginDisplay.ResolveDevice(rawId, slot.Host.Config, refresh: false);
            var sink = new PluginSink(slot.Address(slot.Manifest.Nodes.First(n => n.Id == f.Node)), new(key, kind, label));
            if (_taps.Remove(f.Node, out var old)) old.Sink.Dispose();
            _taps[f.Node] = (key, sink, background);
        }
        RefreshAnalysis();
        Send(new("reply", Id: f.Id, Ok: true));
    }

    internal static void RefreshAnalysis()
    {
        AnalysisDirty = false;
        Dictionary<AnalysisTarget, bool>? demand = null;
        bool telemetryDemand = false;
        int hz = 1;
        void Add(AnalysisTarget key, bool fft)
        {
            demand ??= [];
            demand[key] = fft || demand.GetValueOrDefault(key);
        }
        foreach (var client in _clients ?? [])
        {
            if (!client.Online || client.Host == null) continue;
            bool visible = false;
            foreach (var view in client._views.Values)
                if (view.Visible)
                {
                    visible = true;
                    foreach (var (key, fft) in view.Tree.AudioTargets) Add(key, fft);
                }
            foreach (var tap in client._taps.Values) if (visible || tap.Background) Add(new(tap.Key), false);
            bool spectrum = client._topics.Contains("audio.fft");
            if (visible && client._views.Values.Any(v => v.Visible && v.Tree.Audio)) hz = Math.Max(hz, 60);
            if ((visible || client._background) && (spectrum || client._topics.Contains("audio.meter")))
            {
                hz = Math.Max(hz, client._hz);
                foreach (string key in client._targets) Add(client.Target(key), spectrum);
            }
            if (visible && client._topics.Contains("dsp.telemetry") &&
                client.Slot.Instance(client._telemetryStream) is { HasTelemetry: true, Bypassed: false })
            {
                telemetryDemand = true;
                hz = Math.Max(hz, Math.Clamp(client._hz, 1, 60));
            }
        }
        if (demand == null && !telemetryDemand)
        {
            _analysis?.Dispose();
            _analysis = null;
            return;
        }
        (_analysis ??= new PluginAnalysis(_clients![0].Host)).Update(demand ?? [], hz);
    }

    internal static void PublishAnalysis(PluginAnalysis sender)
    {
        foreach (var c in _clients ?? [])
        {
            bool visible = c._views.Values.Any(v => v.Visible);
            if (!c.Online || !c._background && !visible) continue;
            foreach (var v in c._views.Values)
                if (v.Visible && v.Tree.AudioTargets.Any(pair => sender.Tracks.GetValueOrDefault(pair.Key)?.Changed == true))
                    v.Invalidate();
            if (visible && c._topics.Contains("dsp.telemetry") && c.Slot.Session is { Congested: false } &&
                c.Slot.Instance(c._telemetryStream) is { HasTelemetry: true, Bypassed: false } dsp)
            {
                long nowTel = Environment.TickCount64;
                if (nowTel >= c._telemetryDue && Interlocked.CompareExchange(ref c._telemetryReading, 1, 0) == 0)
                {
                    c._telemetryDue = nowTel + Math.Max(16, 1000 / Math.Clamp(c._hz, 1, 60));
                    string? stream = c._telemetryStream;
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
            if (!c._topics.Contains("audio.meter") && !c._topics.Contains("audio.fft") || c._targets.Length == 0 || c.Slot.Session is not { } channel) continue;
            long now = Environment.TickCount64;
            if (now < c._due) continue;
            c._due = now + Math.Max(1, 1000 / c._hz);
            int n = c._targets.Length;
            for (int i = 0; i < n && !channel.Congested; i++)
            {
                string key = c._targets[(int)(c._cursor++ % (uint)n)];
                if (!sender.Tracks.TryGetValue(c.Target(key), out var track) || !c._background && !c.InitialReading &&
                    c._sent.GetValueOrDefault(key) == track.Version) continue;
                c._sent[key] = track.Version;
                string? context = key == "system" ? null : key;
                if (c._topics.Contains("audio.meter")) c.Send(c._jsonEvents
                    ? new PluginEvent(key, Level: track.Level).Frame("audio.meter")
                    : new("event", Node: "audio.meter", Value: UiData.F(track.Level), Text: context));
                if (c._topics.Contains("audio.fft")) c.Send(c._jsonEvents
                    ? new PluginEvent(key, Bins: track.Bins).Frame("audio.fft")
                    : new("event", Node: "audio.fft", Value: track.Spectrum, Text: context));
            }
            c.InitialReading = false;
        }
    }
}

// One timer for all visible views. A process shared by an app and a group is
// captured once. Combine samples before the FFT, never add logarithmic bins.
internal sealed class PluginAnalysis(ApplicationHost host) : IDisposable
{
    internal const int Size = 512, MaxSize = 4096;
    internal readonly Dictionary<AnalysisTarget, Track> Tracks = [];
    private readonly Dictionary<string, PluginCapture> _streams = [];
    private Complex[] _fft = [];
    private IDisposable? _timer;
    private int _period;
    private long _reconcile;
    internal sealed class Track(AnalysisTarget target)
    {
        internal string[] Inputs = [target.Key];
        internal readonly int Window = target.Size;
        private double[]? _hann;
        internal bool Fft, Changed;
        internal long Version;
        internal readonly float[] Bins = new float[target.Bands];
        internal float Level = -1;
        private string? _spectrum;
        internal string Spectrum => _spectrum ??= string.Join(",", Bins.Select(UiData.F));

        internal void Read(ReadOnlySpan<float> samples, Span<Complex> fft)
        {
            if (Fft && _hann == null)
            {
                _hann = new double[Window];
                for (int i = 0; i < Window; i++) _hann[i] = .5 - .5 * Math.Cos(2 * Math.PI * i / (Window - 1));
            }
            float peak = 0;
            for (int i = 0; i < Window; i++)
            {
                float sample = samples[i];
                if (!float.IsFinite(sample)) sample = 0;
                peak = Math.Max(peak, Math.Abs(sample));
                if (Fft) fft[i] = sample * _hann![i];
            }
            peak = Math.Min(1, peak);
            Changed = peak != Level;
            Level = peak;
            if (!Fft) return;
            Span<float> previous = stackalloc float[Bins.Length];
            Bins.CopyTo(previous);
            if (peak == 0) Array.Clear(Bins);
            else Analyze(fft[..Window], Bins);
            if (!previous.SequenceEqual(Bins)) { Changed = true; _spectrum = null; }
        }
    }

    internal void Update(Dictionary<AnalysisTarget, bool> demand, int hz)
    {
        int size = 0;
        foreach (var old in Tracks.Keys.Except(demand.Keys).ToArray()) Tracks.Remove(old);
        foreach (var (key, fft) in demand)
        {
            if (!Tracks.TryGetValue(key, out var track)) Tracks[key] = track = new(key);
            track.Fft = fft;
            if (fft) size = Math.Max(size, key.Size);
        }
        if (_fft.Length != size) _fft = new Complex[size];
        Reconcile();
        _period = Math.Max(1, 1000 / hz);
        _timer?.Dispose();
        _timer = host.ScheduleOnce(TimeSpan.FromMilliseconds(_period), Tick);
    }

    private void Reconcile()
    {
        HashSet<string> requested = [];
        foreach (var (target, track) in Tracks)
        {
            string key = target.Key;
            if (key.StartsWith("group:", StringComparison.Ordinal))
                track.Inputs = host.Audio.Groups.AnalysisMembers(key[6..]) ?? track.Inputs;
            foreach (string source in track.Inputs)
                if (!source.StartsWith("group:", StringComparison.Ordinal)) requested.Add(source);
        }
        foreach (string key in _streams.Keys.Except(requested).ToArray())
            if (_streams.Remove(key, out var stream)) stream.Dispose();
        foreach (string key in requested)
            if (!_streams.ContainsKey(key)) _streams.Add(key, new(key));
        foreach (var (key, stream) in _streams) stream.Taps = PluginUi.Taps(key);
        PluginCapture.Attach(_streams);
    }

    private void Tick()
    {
        if (_timer == null) return;
        if (Environment.TickCount64 >= _reconcile)
        {
            _reconcile = Environment.TickCount64 + 500;
            if (Tracks.Keys.Any(k => k.Key.StartsWith("group:", StringComparison.Ordinal) || k.Key.StartsWith("plugin:", StringComparison.Ordinal))) Reconcile();
        }
        Span<float> buffer = stackalloc float[MaxSize];
        foreach (var track in Tracks.Values)
        {
            var samples = buffer[..track.Window];
            samples.Clear();
            foreach (string key in track.Inputs) _streams.GetValueOrDefault(key)?.Mix(samples);
            track.Read(samples, _fft);
            if (track.Changed) track.Version++;
        }
        PluginUi.PublishAnalysis(this);
        _timer = host.ScheduleOnce(TimeSpan.FromMilliseconds(_period), Tick);
    }

    internal static void Analyze(Span<Complex> data, float[] bins)
    {
        int size = data.Length;
        for (int i = 1, j = 0; i < size; i++)
        {
            int bit = size >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (data[i], data[j]) = (data[j], data[i]);
        }
        for (int n = 2; n <= size; n *= 2)
        {
            var step = Complex.FromPolarCoordinates(1, -2 * Math.PI / n);
            for (int i = 0; i < size; i += n)
            {
                var w = Complex.One;
                for (int j = i; j < i + n / 2; j++, w *= step)
                {
                    var a = data[j];
                    var b = data[j + n / 2] * w;
                    data[j] = a + b;
                    data[j + n / 2] = a - b;
                }
            }
        }
        Array.Clear(bins);
        for (int i = 1; i < size / 2; i++)
        {
            int band = i * bins.Length / (size / 2);
            bins[band] = Math.Max(bins[band], (float)Math.Min(1, data[i].Magnitude * 4 / size));
        }
    }
    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        foreach (var stream in _streams.Values) stream.Dispose();
        PluginCapture.Attach(null);
    }
}
