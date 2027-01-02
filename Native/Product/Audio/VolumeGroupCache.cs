using SonicRoute.Core;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed class VolumeGroup(int pid) : IDisposable
{
    internal readonly int Pid = pid;
    internal readonly long Expires = Environment.TickCount64 + 5000;
    private readonly MtaLifetime _apartment = new();
    internal readonly List<Com> Sources = new();
    internal bool Complete = true;
    internal bool IsFresh => Complete && Sources.Count != 0 && Environment.TickCount64 < Expires;

    public void Dispose()
    {
        foreach (var source in Sources) source.Dispose();
        _apartment.Dispose();
    }
}

// ProductAudio locks this cache for the whole volume transaction, including the
// last COM read/write. Expiration takes the same lock and never scans devices.
internal sealed class VolumeGroupCache
{
    internal const int Capacity = 64;
    private readonly OrderedDictionary<(int Pid, Flow Flow), VolumeGroup> _entries = new();
    private Timer? _expiry;
    internal int Count => _entries.Count;
    internal VolumeGroup? Find(int pid, Flow flow) => _entries.GetValueOrDefault((pid, flow));

    internal void Add(VolumeGroup group, Flow flow)
    {
        // Both individual and batch discovery transfer ownership here.
        try
        {
            if (Count == Capacity)
            {
                RemoveExpired();
                if (Count == Capacity) RemoveFirst();
            }
            _entries.Add((group.Pid, flow), group);
            if (_expiry != null) return;
            // Avoid retaining the caller's execution context for the cache lifetime.
            using (ExecutionContext.SuppressFlow())
                _expiry = new Timer(static state => ((VolumeGroupCache)state!).Expire(), this,
                    NextDelay(), Timeout.Infinite);
        }
        catch
        {
            if (ReferenceEquals(Find(group.Pid, flow), group)) _entries.Remove((group.Pid, flow));
            group.Dispose();
            throw;
        }
    }

    internal void Remove(int pid, Flow flow)
    {
        if (!_entries.Remove((pid, flow), out var group)) return;
        group.Dispose();
        if (Count == 0) Cancel();
    }

    private void RemoveFirst()
    {
        var group = _entries.GetAt(0).Value;
        _entries.RemoveAt(0);
        group.Dispose();
    }

    internal void RemoveExpired()
    {
        long now = Environment.TickCount64;
        while (Count > 0 && _entries.GetAt(0).Value.Expires <= now) RemoveFirst();
        if (Count == 0) Cancel();
    }

    private long NextDelay() => Math.Max(1, _entries.GetAt(0).Value.Expires - Environment.TickCount64);

    private void Expire()
    {
        try
        {
            using var apartment = new MtaScope();
            lock (this)
            {
                // A clear or a refresh may have won the race with a queued timer.
                RemoveExpired();
                if (Count > 0) _expiry!.Change(NextDelay(), Timeout.Infinite);
            }
        }
        catch (Exception error) { ExceptionDiagnostics.RecordRateLimited("VolumeCache.Expiry", error); }
    }

    internal void Clear()
    {
        Cancel();
        foreach (var group in _entries.Values) group.Dispose();
        _entries.Clear();
    }

    private void Cancel()
    {
        _expiry?.Dispose();
        _expiry = null;
    }
}
