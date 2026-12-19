using System.Numerics;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginUi
{
    private static PluginAnalysis? _analysis;
    internal static bool AnalysisDirty;
    private string[] _targets = ["system"];
    internal bool InitialReading;
    internal static PluginAnalysis.Track? Analysis(string key) => _analysis?.Tracks.GetValueOrDefault(key);

    internal static void RefreshAnalysis()
    {
        AnalysisDirty = false;
        Dictionary<string, bool>? demand = null;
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
            bool spectrum = client._topics.Contains("audio.fft");
            if (visible && (spectrum || client._topics.Contains("audio.meter")))
                foreach (string key in client._targets) Add(key, spectrum);
        }
        if (demand == null)
        {
            _analysis?.Dispose();
            _analysis = null;
            return;
        }
        (_analysis ??= new PluginAnalysis(_clients![0].Host)).Update(demand);
    }

    internal static void PublishAnalysis(PluginAnalysis sender)
    {
        foreach (var c in _clients ?? [])
        {
            if (!c.Online || !c._views.Values.Any(v => v.Visible)) continue;
            foreach (var v in c._views.Values)
                if (v.Visible && v.Tree.AudioTargets.Any(pair => sender.Tracks.GetValueOrDefault(pair.Key)?.Changed == true))
                    v.Invalidate();
            foreach (string key in c._targets)
            {
                if (!sender.Tracks.TryGetValue(key, out var track) || !track.Changed && !c.InitialReading) continue;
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
    private int _ticks;
    internal sealed class Track(string key)
    {
        internal string[] Inputs = [key];
        internal bool Fft, Changed;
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

    internal void Update(Dictionary<string, bool> demand)
    {
        foreach (string old in Tracks.Keys.Except(demand.Keys).ToArray()) Tracks.Remove(old);
        foreach (var (key, fft) in demand)
        {
            if (!Tracks.TryGetValue(key, out var track)) Tracks[key] = track = new(key);
            track.Fft = fft;
        }
        Reconcile();
        _timer ??= host.ScheduleOnce(TimeSpan.FromMilliseconds(50), Tick);
    }

    private void Reconcile()
    {
        HashSet<string> requested = [];
        foreach (var (key, track) in Tracks)
        {
            if (key.StartsWith("group:", StringComparison.Ordinal))
                track.Inputs = host.Audio.Groups.AnalysisMembers(key[6..]) ?? track.Inputs;
            foreach (string source in track.Inputs)
                if (requested.Count < 32 && !source.StartsWith("group:", StringComparison.Ordinal)) requested.Add(source);
        }
        foreach (string key in _streams.Keys.Except(requested).ToArray())
            if (_streams.Remove(key, out var stream)) stream.Dispose();
        foreach (string key in requested)
            if (!_streams.ContainsKey(key)) _streams.Add(key, new(key));
        PluginCapture.Attach(_streams);
    }

    private void Tick()
    {
        if (_timer == null) return;
        if (++_ticks % 10 == 0 && Tracks.Keys.Any(k => k.StartsWith("group:", StringComparison.Ordinal) ||
            k.StartsWith("plugin:", StringComparison.Ordinal))) Reconcile();
        Span<float> samples = stackalloc float[Size];
        foreach (var track in Tracks.Values)
        {
            samples.Clear();
            foreach (string key in track.Inputs) _streams.GetValueOrDefault(key)?.Mix(samples);
            track.Read(samples, _fft);
        }
        PluginUi.PublishAnalysis(this);
        _timer = host.ScheduleOnce(TimeSpan.FromMilliseconds(50), Tick);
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
