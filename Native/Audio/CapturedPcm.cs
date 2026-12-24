namespace SonicRoute.Native.Audio;

internal readonly record struct CaptureTiming(long Arrival, long SampleTime, long Generation, long Sequence, double ClockRate)
{
    internal long EarliestTime => Math.Min(Arrival, SampleTime);
}

// One 32-bit IEEE Float copy from WASAPI. Each queued sink retains a reference and
// returns it after use, so fan-out never copies a packet per device, borrows a WASAPI
// buffer, or incurs intermediate 16-bit PCM quantization loss.
internal sealed class CapturedPcmPool
{
    private readonly CapturedPcm?[] _free = new CapturedPcm[12];

    internal CapturedPcm Rent(int frames, CaptureTiming timing, bool silent, int sampleRate = CapturedPcm.SampleRate)
    {
        for (int i = 0; i < _free.Length; i++)
        {
            if (Volatile.Read(ref _free[i]) == null) continue;
            if (Interlocked.Exchange(ref _free[i], null) is { } found)
            {
                found.Initialize(frames, timing, silent, sampleRate);
                return found;
            }
        }
        return new CapturedPcm(this, frames, timing, silent, sampleRate);
    }

    internal void Return(CapturedPcm packet)
    {
        for (int i = 0; i < _free.Length; i++)
            if (Volatile.Read(ref _free[i]) == null && Interlocked.CompareExchange(ref _free[i], packet, null) == null)
                return;
    }
}

internal sealed class CapturedPcm
{
    internal const int SampleRate = 48_000, Channels = 2, FrameBytes = 8, Pcm16FrameBytes = 4;
    private readonly CapturedPcmPool _pool;
    private int _references;
    private int _sampleCount;
    internal float[] Samples { get; private set; } = [];
    internal ReadOnlySpan<float> Span => Samples.AsSpan(0, _sampleCount);
    internal ReadOnlyMemory<float> Memory => Samples.AsMemory(0, _sampleCount);
    internal int SampleCount => _sampleCount;
    internal int Frames => _sampleCount / Channels;
    internal int SampleRateHz { get; private set; } = SampleRate;
    internal CaptureTiming Timing { get; private set; }
    internal bool Silent { get; private set; }

    internal CapturedPcm(CapturedPcmPool pool, int frames, CaptureTiming timing, bool silent, int sampleRate = SampleRate)
    {
        _pool = pool;
        Initialize(frames, timing, silent, sampleRate);
    }

    internal void Initialize(int frames, CaptureTiming timing, bool silent, int sampleRate = SampleRate)
    {
        int sampleCount = checked(frames * Channels);
        if (Samples.Length < sampleCount) Samples = new float[Math.Max(2048, sampleCount)];
        (_sampleCount, SampleRateHz, Timing, Silent, _references) = (sampleCount, sampleRate, timing, silent, 1);
    }

    // Allows the single capture owner (CaptureTimelineBridge steady-state passthrough) to
    // restamp unified (Generation, Sequence) in place before any downstream sink retains it.
    internal void UpdateTiming(CaptureTiming timing) => Timing = timing;

    internal void MarkSilent() => Silent = true;

    internal void Retain() => Interlocked.Increment(ref _references);
    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0) _pool.Return(this);
    }
}

// Each sink has its own short queue. The lock covers only reference/index
// exchange. Drivers, DSP, and network I/O run outside it.
internal sealed class CapturedPcmQueue(int capacityFrames) : IDisposable
{
    private readonly object _gate = new();
    private readonly CapturedPcm?[] _packets = new CapturedPcm[32];
    private int _head, _count, _frames;
    private long _dropped;
    private bool _closed;
    internal int Frames => Volatile.Read(ref _frames);
    internal long Dropped => Interlocked.Read(ref _dropped);

    // Return true only for an empty-to-readable transition, to coalesce wakes.
    internal bool Write(CapturedPcm packet)
    {
        lock (_gate)
        {
            if (_closed) return false;
            bool wake = _count == 0;
            while (_count > 0 && (_count == _packets.Length || _frames + packet.Frames > capacityFrames))
                DropHead();
            packet.Retain();
            _packets[(_head + _count) % _packets.Length] = packet;
            _count++;
            Volatile.Write(ref _frames, _frames + packet.Frames);
            return wake;
        }
    }

    internal CapturedPcm? Take()
    {
        lock (_gate) return _count == 0 ? null : TakeHead();
    }

    // Keep the newest packet for the consumer to trim within the packet if needed.
    internal bool Trim(int keepFrames, long oldestArrival)
    {
        lock (_gate)
        {
            bool dropped = false;
            while (_count > 0)
            {
                CapturedPcm packet = _packets[_head]!;
                if (packet.Timing.EarliestTime >= oldestArrival && (_count == 1 || _frames - packet.Frames < keepFrames))
                    break;
                DropHead();
                dropped = true;
            }
            return dropped;
        }
    }

    private CapturedPcm TakeHead()
    {
        CapturedPcm packet = _packets[_head]!;
        _packets[_head] = null;
        _head = (_head + 1) % _packets.Length;
        _count--;
        Volatile.Write(ref _frames, _frames - packet.Frames);
        return packet;
    }

    private void DropHead()
    {
        var packet = TakeHead();
        Interlocked.Add(ref _dropped, packet.Frames);
        packet.Release();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            while (_count > 0) TakeHead().Release();
        }
    }
}
