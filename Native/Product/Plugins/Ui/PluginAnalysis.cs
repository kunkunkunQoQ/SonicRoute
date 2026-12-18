using System.Numerics;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginUi
{
    private static PluginAnalysis? _analysis;
    internal static float Level => _analysis?.Level ?? 0;
    internal static ReadOnlySpan<float> Spectrum => _analysis?.Bins;
    private bool NeedsAudio(PluginView v) => v.Visible && (v.Tree.Audio || _topics.Contains("audio.meter") || _topics.Contains("audio.fft"));
    internal static void RefreshAnalysis()
    {
        if (_clients is { } clients && clients.Any(c => c._views.Values.Any(c.NeedsAudio)))
            _analysis ??= new PluginAnalysis(clients[0].Host);
        else { _analysis?.Dispose(); _analysis = null; }
    }
    internal static void Tick(PluginAnalysis sender)
    {
        if (sender != _analysis || _clients == null) return;
        bool fft = false;
        foreach (var c in _clients)
            foreach (var v in c._views.Values)
                if (v.Visible && (v.Tree.Spectrum || c._topics.Contains("audio.fft"))) fft = true;
        sender.Read(fft);
        string? bins = null;
        foreach (var c in _clients)
        {
            if (!c._views.Values.Any(c.NeedsAudio)) continue;
            foreach (var v in c._views.Values) if (v.Visible && v.Tree.Audio) v.Invalidate();
            if (c._topics.Contains("audio.meter")) c.Send(new("event", Node: "audio.meter", Value: UiData.F(sender.Level)));
            if (c._topics.Contains("audio.fft")) c.Send(new("event", Node: "audio.fft", Value: bins ??= string.Join(",", sender.Bins.Select(UiData.F))));
        }
    }
}

// One process-loopback stream for all visible consumers. The capture callback
// writes a bounded mono history. Analysis and serialization run off that thread.
internal sealed class PluginAnalysis : IDisposable
{
    private const int Size = 512;
    private readonly float[] _history = new float[Size];
    private readonly Complex[] _fft = new Complex[Size];
    private int _cursor;
    private long _last;
    internal readonly float[] Bins = new float[32];
    internal float Level;
    private readonly CancellationTokenSource _stop = new();
    private IDisposable? _timer;
    internal PluginAnalysis(ApplicationHost host)
    {
        var token = _stop.Token;
        _ = Task.Factory.StartNew(() =>
        {
            try
            {
                ProcessCapture.Run((uint)Environment.ProcessId, Guid.NewGuid(), token,
                    p => { if (!p.Silent) Write(p.Span); }, null, excludeProcessTree: true);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Core.ExceptionDiagnostics.Record("Plugin.Analysis", e); }
            finally { _stop.Dispose(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        void Tick()
        {
            PluginUi.Tick(this);
            if (!token.IsCancellationRequested) _timer = host.ScheduleOnce(TimeSpan.FromMilliseconds(50), Tick);
        }
        _timer = host.ScheduleOnce(TimeSpan.FromMilliseconds(50), Tick);
    }
    private void Write(ReadOnlySpan<float> pcm)
    {
        int cursor = _cursor;
        for (int i = Math.Max(0, pcm.Length - 2 * Size); i + 1 < pcm.Length; i += 2)
            _history[cursor++ & (Size - 1)] = (pcm[i] + pcm[i + 1]) * .5f;
        Volatile.Write(ref _cursor, cursor);
        Volatile.Write(ref _last, Environment.TickCount64);
    }
    internal void Read(bool spectrum)
    {
        int start = Volatile.Read(ref _cursor);
        bool silent = Environment.TickCount64 - Volatile.Read(ref _last) > 110;
        Level = 0;
        for (int i = 0; i < Size; i++)
        {
            float sample = silent ? 0 : _history[(start + i) & (Size - 1)];
            Level = Math.Max(Level, Math.Min(1, Math.Abs(sample)));
            if (spectrum) _fft[i] = sample * (.5 - .5 * Math.Cos(2 * Math.PI * i / (Size - 1)));
        }
        if (spectrum) Analyze(_fft, Bins);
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
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }
}
