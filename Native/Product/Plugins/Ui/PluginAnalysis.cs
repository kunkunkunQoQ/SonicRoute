using System.Numerics;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginUi
{
    private static PluginAnalysis? _analysis;
    internal static bool AnalysisDirty;
    private string[] _targets = ["system"];
    internal bool InitialReading;
    internal static PluginAnalysis.Track? Analysis(string key) => _analysis?.Tracks.GetValueOrDefault(key);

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
            var sink = new PluginSink(slot.Address(slot.Manifest.Nodes.First(n => n.Id == f.Node)));
            if (_taps.Remove(f.Node, out var old)) old.Sink.Dispose();
            _taps[f.Node] = (key, sink, background);
        }
        RefreshAnalysis();
        Send(new("reply", Id: f.Id, Ok: true));
    }

    internal static void RefreshAnalysis()
    {
        AnalysisDirty = false;
        Dictionary<string, bool>? demand = null;
        int hz = 1;
        void Add(string key, bool fft)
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
            foreach (var tap in client._taps.Values) if (visible || tap.Background) Add(tap.Key, false);
            bool spectrum = client._topics.Contains("audio.fft");
            if (visible && client._views.Values.Any(v => v.Visible && v.Tree.Audio)) hz = Math.Max(hz, 60);
            if ((visible || client._background) && (spectrum || client._topics.Contains("audio.meter")))
            {
                hz = Math.Max(hz, client._hz);
                foreach (string key in client._targets) Add(key, spectrum);
            }
        }
        if (demand == null)
        {
            _analysis?.Dispose();
            _analysis = null;
            return;
        }
        (_analysis ??= new PluginAnalysis(_clients![0].Host)).Update(demand, hz);
    }

    internal static void PublishAnalysis(PluginAnalysis sender)
    {
        foreach (var c in _clients ?? [])
        {
            if (!c.Online || !c._background && !c._views.Values.Any(v => v.Visible)) continue;
            foreach (var v in c._views.Values)
                if (v.Visible && v.Tree.AudioTargets.Any(pair => sender.Tracks.GetValueOrDefault(pair.Key)?.Changed == true))
                    v.Invalidate();
            if (c._targets.Length == 0 || c.Slot.Session is not { } channel) continue;
            long now = Environment.TickCount64;
            if (now < c._due) continue;
            c._due = now + Math.Max(1, 1000 / c._hz);
            int n = c._targets.Length;
            for (int i = 0; i < n && !channel.Congested; i++)
            {
                string key = c._targets[(int)(c._cursor++ % (uint)n)];
                if (!sender.Tracks.TryGetValue(key, out var track) || !c._background && !c.InitialReading &&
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
    internal const int Size = 512;
    internal readonly Dictionary<string, Track> Tracks = [];
    private readonly Dictionary<string, PluginCapture> _streams = [];
    private readonly Complex[] _fft = new Complex[Size];
    private IDisposable? _timer;
    private int _period;
    private long _reconcile;
    internal sealed class Track(string key)
    {
        internal string[] Inputs = [key];
        internal bool Fft, Changed;
        internal long Version;
        internal readonly float[] Bins = new float[32];
        internal float Level = -1;
        private string? _spectrum;
        internal string Spectrum => _spectrum ??= string.Join(",", Bins.Select(UiData.F));

        internal void Read(ReadOnlySpan<float> samples, Complex[] fft)
        {
            float peak = 0;
            for (int i = 0; i < Size; i++)
            {
                float sample = samples[i];
                if (!float.IsFinite(sample)) sample = 0;
                peak = Math.Max(peak, Math.Abs(sample));
                if (Fft) fft[i] = sample * (.5 - .5 * Math.Cos(2 * Math.PI * i / (Size - 1)));
            }
            peak = Math.Min(1, peak);
            Changed = peak != Level;
            Level = peak;
            if (!Fft) return;
            Span<float> previous = stackalloc float[32];
            Bins.CopyTo(previous);
            if (peak == 0) Array.Clear(Bins);
            else Analyze(fft, Bins);
            if (!previous.SequenceEqual(Bins)) { Changed = true; _spectrum = null; }
        }
    }

    internal void Update(Dictionary<string, bool> demand, int hz)
    {
        foreach (string old in Tracks.Keys.Except(demand.Keys).ToArray()) Tracks.Remove(old);
        foreach (var (key, fft) in demand)
        {
            if (!Tracks.TryGetValue(key, out var track)) Tracks[key] = track = new(key);
            track.Fft = fft;
        }
        Reconcile();
        _period = Math.Max(1, 1000 / hz);
        _timer?.Dispose();
        _timer = host.ScheduleOnce(TimeSpan.FromMilliseconds(_period), Tick);
    }

    private void Reconcile()
    {
        HashSet<string> requested = [];
        foreach (var (key, track) in Tracks)
        {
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
            if (Tracks.Keys.Any(k => k.StartsWith("group:", StringComparison.Ordinal) || k.StartsWith("plugin:", StringComparison.Ordinal))) Reconcile();
        }
        Span<float> samples = stackalloc float[Size];
        foreach (var track in Tracks.Values)
        {
            samples.Clear();
            foreach (string key in track.Inputs) _streams.GetValueOrDefault(key)?.Mix(samples);
            track.Read(samples, _fft);
            if (track.Changed) track.Version++;
        }
        PluginUi.PublishAnalysis(this);
        _timer = host.ScheduleOnce(TimeSpan.FromMilliseconds(_period), Tick);
    }

    internal static void Analyze(Complex[] data, float[] bins)
    {
        for (int i = 1, j = 0; i < Size; i++)
        {
            int bit = Size >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (data[i], data[j]) = (data[j], data[i]);
        }
        for (int n = 2; n <= Size; n *= 2)
        {
            var step = Complex.FromPolarCoordinates(1, -2 * Math.PI / n);
            for (int i = 0; i < Size; i += n)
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
        for (int i = 1; i < Size / 2; i++) bins[i / 8] = Math.Max(bins[i / 8], (float)Math.Min(1, data[i].Magnitude * 4 / Size));
    }
    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        foreach (var stream in _streams.Values) stream.Dispose();
        PluginCapture.Attach(null);
    }
}
