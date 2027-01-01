using System.Diagnostics;

namespace SonicRoute.Native.Product;

// Each active group input owns one single-producer, multi-reader stereo
// timeline. Stamp blocks on the host clock, absorb packet jitter and keep
// disconnected inputs silent. The audio callback never waits on a consumer.
internal sealed class PluginMixInput
{
    private const int Frames = 16384;
    private readonly float[] _samples = new float[Frames * 2];
    private long _end;
    internal static long Now => (long)(Stopwatch.GetTimestamp() * (48000d / Stopwatch.Frequency));

    internal void Push(ReadOnlySpan<float> input, long now)
    {
        int n = input.Length / 2;
        long end = _end;
        long start = now - n;
        if (end != 0 && Math.Abs(start - end) <= 960) start = end;
        else if (start < end) start = end;
        else if (start - end >= Frames) Array.Clear(_samples);
        else for (long i = end; i < start; i++)
        {
            int offset = (int)(i & (Frames - 1)) * 2;
            _samples[offset] = _samples[offset + 1] = 0;
        }
        for (int i = Math.Max(0, n - Frames); i < n; i++)
        {
            int offset = (int)((start + i) & (Frames - 1)) * 2;
            _samples[offset] = input[i * 2];
            _samples[offset + 1] = input[i * 2 + 1];
        }
        Volatile.Write(ref _end, start + n);
    }

    internal bool Add(Span<float> mix, long start)
    {
        long end = Volatile.Read(ref _end);
        if (end == 0 || start >= end || start < end - Frames) return false;
        int n = (int)Math.Min(mix.Length / 2, end - start);
        for (int i = 0; i < n; i++)
        {
            int offset = (int)((start + i) & (Frames - 1)) * 2;
            mix[i * 2] += _samples[offset];
            mix[i * 2 + 1] += _samples[offset + 1];
        }
        return true;
    }
}

internal sealed class PluginMix(string key) : IDisposable
{
    internal string[] Members = [];
    internal volatile PluginMixInput[] Inputs = [];
    private readonly float[] _block = new float[960];
    private long _cursor;
    private readonly long _stream = (uint)HashCode.Combine("group.tap", key);
    private int _references = 1;
    private int _closed;

    internal void Pump(PluginSink[] sinks, long now)
    {
        Interlocked.Increment(ref _references);
        try { if (Volatile.Read(ref _closed) == 0) Mix(sinks, now); }
        finally { Release(); }
    }

    private void Mix(PluginSink[] sinks, long now)
    {
        // 30 ms alignment buffer. Bound catch-up after suspension.
        long until = now - 1440;
        if (_cursor == 0 || until - _cursor > 4800) _cursor = until - 480;
        while (_cursor + 480 <= until)
        {
            Array.Clear(_block);
            bool any = false;
            foreach (var source in Inputs) any |= source.Add(_block, _cursor);
            _cursor += 480;
            if (!any) continue;
            for (int i = 0; i < _block.Length; i++)
                _block[i] = float.IsFinite(_block[i]) ? Math.Clamp(_block[i], -1, 1) : 0;
            foreach (var sink in sinks) if (sink.Online && sink.Raw) sink.Write(_block);
            if (PluginHost.Current?.Effects is { Length: > 0 } effects)
                foreach (var dsp in effects)
                    if (dsp.Matches(key, key[6..], null)) dsp.Apply(_block, _stream);
            foreach (var sink in sinks) if (sink.Online && !sink.Raw) sink.Write(_block);
        }
    }
    private void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0 && Interlocked.Exchange(ref _closed, 2) == 1)
            PluginHost.ReleaseDspStream(_stream);
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _closed, 1, 0) == 0) Release();
    }
}
