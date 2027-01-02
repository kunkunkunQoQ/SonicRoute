using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

// Metadata only. A session control or endpoint COM reference must never escape
// its owner's apartment via this cache. Callbacks only advance the revision.
internal static class AudioTopologyService
{
    internal readonly record struct Snapshot(Endpoint[] Items, long Revision, bool Complete)
    {
        internal bool Current => Complete && Revision == DeviceNotificationHub.Revision;
        internal Endpoint[] RequireComplete() => Current ? Items :
            throw new COMException("Incomplete audio device snapshot.", unchecked((int)0x800704D5));
    }

    internal sealed class Catalog
    {
        private Snapshot _published;
        private long _readAt;
        // A short lifetime bounds missed notifications. No watcher, timer or
        // device enumeration is started just to populate the cache.
        internal Snapshot Read(Flow flow, Endpoints? devices, bool force, Func<Snapshot>? probe = null)
        {
            lock (this)
            {
                long now = Environment.TickCount64;
                if (!force && (probe != null || DeviceNotificationHub.Observed) && _published.Current && now - _readAt < 500)
                    return _published;
                Snapshot next = probe != null ? probe() : Enumerate(flow, devices);
                if (next.Current)
                {
                    _published = next;
                    _readAt = now;
                }
                else _readAt = now - 500;
                return next;
            }
        }
    }

    // One bounded recovery sequence per failure. Only subscribers with demand
    // use it, and releasing the subscription cancels any outstanding delay.
    internal sealed class Recovery(Action retry) : IDisposable
    {
        private readonly object _gate = new();
        private CancellationTokenSource? _pending;
        private int _attempt;
        private bool _disposed;

        internal void Report(bool complete)
        {
            lock (_gate)
            {
                if (_disposed) return;
                if (complete)
                {
                    _pending?.Cancel();
                    _pending = null;
                    _attempt = 0;
                }
                else if (_pending == null && _attempt < 2)
                    _ = RetryAsync(_pending = new(), ++_attempt);
            }
        }

        private async Task RetryAsync(CancellationTokenSource stop, int attempt)
        {
            try
            {
                await Task.Delay(attempt == 1 ? 350 : 1500, stop.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_pending != stop || _disposed) return;
                    _pending = null;
                }
                retry();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { ExceptionDiagnostics.RecordRateLimited("AudioTopology.Retry", ex); }
            finally { stop.Dispose(); }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _pending?.Cancel();
                _pending = null;
            }
        }
    }

    private static readonly Catalog Render = new(), Capture = new();

    internal static Snapshot Read(Flow flow, Endpoints? devices = null, bool force = false) =>
        (flow == Flow.Render ? Render : Capture).Read(flow, devices, force);

    private static Snapshot Enumerate(Flow flow, Endpoints? devices)
    {
        if (devices == null)
        {
            using var mta = new MtaScope();
            using var source = new Endpoints();
            return Enumerate(flow, source);
        }
        long version = DeviceNotificationHub.Revision;
        var items = devices.Active(flow, out bool complete);
        return new(items, version, complete);
    }

    // Keep controls local to the caller. Report both levels of partial enumeration.
    internal static bool VisitSessions(Endpoints devices, Flow flow, Action<uint, uint, Com> visit) =>
        VisitSessions(devices, Read(flow, devices), visit);

    internal static bool VisitSessions(Endpoints devices, Snapshot snapshot, Action<uint, uint, Com> visit)
    {
        bool complete = true;
        foreach (var item in snapshot.Items)
        {
            try
            {
                using var endpoint = devices.Open(item.Id);
                complete &= Endpoints.TryVisitSessions(endpoint, visit);
            }
            catch (COMException ex)
            {
                complete = false;
                ExceptionDiagnostics.RecordRateLimited("AudioTopology.VisitSessions", ex);
            }
        }
        return complete && snapshot.Current;
    }

    internal readonly record struct Sessions(int[] Pids, bool Complete);
    private static readonly object SessionGate = new();
    private static Task<Sessions>? _reading;
    private static long _readingRevision;
    private static long _sessionRevision;
    internal static long SessionRevision => Interlocked.Read(ref _sessionRevision);

    internal static void SessionCreated()
    {
        lock (SessionGate)
        {
            Interlocked.Increment(ref _sessionRevision);
            _reading = null;
        }
    }

    // Only simultaneous consumers join a walk. A later command always gets a
    // fresh membership list, even on systems without creation notifications.
    internal static Task<Sessions> PlaybackAsync()
    {
        lock (SessionGate)
        {
            long revision = DeviceNotificationHub.Revision;
            if (_reading is { IsCompleted: false } && revision == _readingRevision) return _reading;
            _readingRevision = revision;
            return _reading = Task.Run(static () =>
            {
                try
                {
                    using var mta = new MtaScope();
                    using var devices = new Endpoints();
                    var ids = new HashSet<int>();
                    bool complete = VisitSessions(devices, Flow.Render, (pid, _, _) =>
                    {
                        if (pid is > 0 and <= int.MaxValue) ids.Add((int)pid);
                    });
                    return new Sessions(ids.ToArray(), complete);
                }
                catch (COMException ex)
                {
                    ExceptionDiagnostics.RecordRateLimited("AudioTopology.Playback", ex);
                    return new Sessions([], false);
                }
            });
        }
    }
}
