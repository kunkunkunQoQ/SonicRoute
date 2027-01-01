using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Numerics;

namespace SonicRoute.Native.Product;

// Single producer / single consumer. Each route owns its own ring, even when
// several apps feed one plugin node. Never trust offsets or sizes from the peer.
internal sealed unsafe class PluginRing : IDisposable
{
    internal const int Capacity = 8192, Header = 192;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _ptr;
    private int _users = 1, _closed, _paused, _dry;
    private long _drops;
    internal string Node { get; init; } = "";
    internal volatile string? CaptureState;
    internal int Retries;
    internal bool AllowDryToggle { get; init; }
    internal bool Dry
    {
        get => Volatile.Read(ref _dry) != 0;
        set { Volatile.Write(ref _dry, value ? 1 : 0); PublishState(false); }
    }
    private long _lastTransfer;
    internal double TransferMs => Interlocked.Read(ref _lastTransfer) * 1000d / Stopwatch.Frequency;
    internal double QueuedMs
    {
        get
        {
            if (!Acquire()) return 0;
            try
            {
                long written = Volatile.Read(ref *(long*)(_ptr + 64));
                return Math.Clamp(written - Volatile.Read(ref *(long*)(_ptr + 128)), 0, Capacity) / 48d;
            }
            finally { Release(); }
        }
    }
    internal long Dropped => Interlocked.Read(ref _drops);
    internal string Name { get; } = @"Local\SonicRoute." + Guid.NewGuid().ToString("N");
    internal string Signal => Name + ".data";
    internal EventWaitHandle Event { get; }
    internal bool Paused
    {
        set { Volatile.Write(ref _paused, value ? 1 : 0); PublishState(false); }
    }
    private void PublishState(bool silent)
    {
        if (!Acquire()) return;
        try { Volatile.Write(ref *(uint*)(_ptr + 88), StateBits(silent)); }
        finally { Release(); }
    }
    private uint StateBits(bool silent) =>
        (silent ? 1u : 0u) | (Volatile.Read(ref _paused) != 0 ? 2u : 0u) | (Volatile.Read(ref _dry) != 0 ? 4u : 0u);

    internal PluginRing()
    {
        const int bytes = Header + Capacity * 8;
        _map = MemoryMappedFile.CreateNew(Name, bytes);
        _view = _map.CreateViewAccessor(0, bytes);
        Event = new EventWaitHandle(false, EventResetMode.AutoReset, Signal, out var created);
        if (!created) throw new IOException();
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _ptr);
        *(int*)_ptr = 0x31525253; // SRR1
        *(int*)(_ptr + 4) = Capacity;
        *(uint*)(_ptr + 8) = 1u; // Extended header flags: offsets 72=drops(i64), 80=timestampUs(i64), 88=stateFlags(u32)
    }

    internal int Write(ReadOnlySpan<float> samples, float gain = 1, bool silent = false)
    {
        if (!Acquire()) return 0;
        try
        {
            int frames = samples.Length / 2;
            ref long cursor = ref *(long*)(_ptr + 64);
            long w = Volatile.Read(ref cursor), r = Volatile.Read(ref *(long*)(_ptr + 128));
            bool paused = Volatile.Read(ref _paused) != 0;
            if (paused)
            {
                Volatile.Write(ref *(uint*)(_ptr + 88), StateBits(silent || gain == 0));
                return 0;
            }
            if (frames > Capacity || (ulong)(w - r) > (ulong)(Capacity - frames))
            {
                long totalDrops = Interlocked.Add(ref _drops, frames);
                Volatile.Write(ref *(long*)(_ptr + 72), totalDrops);
                Volatile.Write(ref *(uint*)(_ptr + 88), StateBits(silent || gain == 0));
                return 0;
            }
            long start = Stopwatch.GetTimestamp();
            int startFrame = (int)w & (Capacity - 1);
            int firstFrames = Math.Min(frames, Capacity - startFrame);
            int secondFrames = frames - firstFrames;
            float* ringBase = (float*)(_ptr + Header);
            CopyGain(samples[..(firstFrames * 2)], new Span<float>(ringBase + startFrame * 2, firstFrames * 2), gain);
            if (secondFrames > 0)
                CopyGain(samples.Slice(firstFrames * 2, secondFrames * 2), new Span<float>(ringBase, secondFrames * 2), gain);
            Volatile.Write(ref *(long*)(_ptr + 80), Stopwatch.GetElapsedTime(0, start).Ticks / 10);
            Volatile.Write(ref *(uint*)(_ptr + 88), StateBits(silent || gain == 0));
            Volatile.Write(ref cursor, w + frames);
            Event.Set();
            Interlocked.Exchange(ref _lastTransfer, Stopwatch.GetTimestamp() - start);
            return frames;
        }
        finally { Release(); }

        static void CopyGain(ReadOnlySpan<float> src, Span<float> dst, float gain)
        {
            if (gain == 0f) { dst.Clear(); return; }
            if (gain == 1f) { src.CopyTo(dst); return; }
            int i = 0;
            if (Vector.IsHardwareAccelerated && src.Length >= Vector<float>.Count)
            {
                var scale = new Vector<float>(gain);
                int limit = src.Length - Vector<float>.Count;
                for (; i <= limit; i += Vector<float>.Count)
                    (new Vector<float>(src.Slice(i)) * scale).CopyTo(dst.Slice(i));
            }
            for (; i < src.Length; i++) dst[i] = src[i] * gain;
        }
    }

    internal int Read(Span<float> target)
    {
        if (!Acquire()) return 0;
        try
        {
            ref long cursor = ref *(long*)(_ptr + 128);
            long r = Volatile.Read(ref cursor), w = Volatile.Read(ref *(long*)(_ptr + 64));
            if ((ulong)(w - r) > Capacity) throw new InvalidDataException("Invalid ring cursor");
            int frames = Math.Min((int)(w - r), target.Length / 2);
            if (frames == 0) return 0;
            long start = Stopwatch.GetTimestamp();
            int startFrame = (int)r & (Capacity - 1);
            int firstFrames = Math.Min(frames, Capacity - startFrame);
            int secondFrames = frames - firstFrames;
            float* ringBase = (float*)(_ptr + Header);
            CopySanitized(new ReadOnlySpan<float>(ringBase + startFrame * 2, firstFrames * 2), target[..(firstFrames * 2)]);
            if (secondFrames > 0)
                CopySanitized(new ReadOnlySpan<float>(ringBase, secondFrames * 2), target.Slice(firstFrames * 2, secondFrames * 2));
            Volatile.Write(ref cursor, r + frames);
            Interlocked.Exchange(ref _lastTransfer, Stopwatch.GetTimestamp() - start);
            return frames;
        }
        finally { Release(); }

        static void CopySanitized(ReadOnlySpan<float> src, Span<float> dst)
        {
            int i = 0;
            if (Vector.IsHardwareAccelerated && src.Length >= Vector<float>.Count)
            {
                var min = new Vector<float>(-1f);
                var max = new Vector<float>(1f);
                var maxFinite = new Vector<float>(float.MaxValue);
                int limit = src.Length - Vector<float>.Count;
                for (; i <= limit; i += Vector<float>.Count)
                {
                    var v = new Vector<float>(src.Slice(i));
                    var finite = Vector.LessThanOrEqual(Vector.Abs(v), maxFinite);
                    var clamped = Vector.Min(Vector.Max(v, min), max);
                    Vector.ConditionalSelect(finite, clamped, Vector<float>.Zero).CopyTo(dst.Slice(i));
                }
            }
            for (; i < src.Length; i++)
            {
                float x = src[i];
                dst[i] = float.IsFinite(x) ? Math.Clamp(x, -1f, 1f) : 0f;
            }
        }
    }

    private bool Acquire()
    {
        if (Volatile.Read(ref _closed) != 0) return false;
        Interlocked.Increment(ref _users);
        if (Volatile.Read(ref _closed) == 0) return true;
        Release();
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) Release();
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _users) != 0 || Interlocked.Exchange(ref _freed, 1) != 0) return;
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _map.Dispose();
        Event.Dispose();
    }
    private int _freed;
}
