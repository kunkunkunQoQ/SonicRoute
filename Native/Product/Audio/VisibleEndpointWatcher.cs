using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

/// <summary>
/// Event-driven WASAPI endpoint volume/mute watcher active ONLY while at least one audio UI
/// surface (Quick Panel, Output Volumes Popup, or Routing Canvas) is visible.
/// Zero polling, zero timers, and zero COM subscriptions while idle/hidden.
/// </summary>
internal sealed class VisibleEndpointWatcher(Action<VolumeUpdate> onExternalVolume) : IDisposable
{
    [Flags]
    private enum Work { None = 0, Sync = 1, Stop = 2 }

    private readonly record struct EndpointKey(Flow Flow, string Id)
    {
        public bool Equals(EndpointKey other) => Flow == other.Flow && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);
        public override int GetHashCode() => HashCode.Combine(Flow, StringComparer.OrdinalIgnoreCase.GetHashCode(Id));
    }

    private sealed class Entry(Com volume, Subscription subscription) : IDisposable
    {
        public void Dispose()
        {
            try { subscription.Dispose(); }
            catch (Exception e) { ExceptionDiagnostics.RecordRateLimited("VisibleEndpointWatcher.Unregister", e); }
            finally { volume.Dispose(); }
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<EndpointKey, Entry> _entries = new();
    private IDisposable? _topology;
    private MtaLifetime? _apartment;
    private Task _worker = Task.CompletedTask;
    private Work _pending;
    private bool _running, _active, _disposed;

    internal void SetActive(bool active)
    {
        lock (_gate)
        {
            if (_disposed || _active == active) return;
            _active = active;
            EnqueueLocked(Work.Sync);
        }
    }

    internal void InvalidateTopology()
    {
        lock (_gate)
        {
            if (_disposed || !_active) return;
            EnqueueLocked(Work.Sync);
        }
    }

    private void EnqueueLocked(Work work)
    {
        _pending |= work;
        if (_running) return;
        _running = true;
        _worker = Task.Run(Drain);
    }

    private void Drain()
    {
        while (true)
        {
            Work work;
            bool shouldWatch;
            lock (_gate)
            {
                work = _pending;
                _pending = Work.None;
                shouldWatch = _active && !_disposed && (work & Work.Stop) == 0;
                if (work == Work.None)
                {
                    _running = false;
                    return;
                }
            }

            try
            {
                using var mta = new MtaScope();
                if (!shouldWatch)
                    ReleaseAll();
                else
                    SyncEndpoints();
            }
            catch (Exception ex)
            {
                ExceptionDiagnostics.RecordRateLimited("VisibleEndpointWatcher.Drain", ex);
            }
        }
    }

    private void SyncEndpoints()
    {
        _apartment ??= new MtaLifetime();
        if (_topology == null)
        {
            try { _topology = ProductAudio.WatchDevices(InvalidateTopology); }
            catch (COMException ex) { ExceptionDiagnostics.RecordRateLimited("VisibleEndpointWatcher.Devices", ex); }
        }

        var wanted = new HashSet<EndpointKey>();
        using var devices = new Endpoints();
        foreach (Flow flow in new[] { Flow.Render, Flow.Capture })
        {
            Endpoint[] active;
            try
            {
                active = devices.Active(flow, out bool complete).ToArray();
                if (!complete) wanted.UnionWith(_entries.Keys.Where(k => k.Flow == flow));
            }
            catch (COMException ex)
            {
                wanted.UnionWith(_entries.Keys.Where(k => k.Flow == flow));
                ExceptionDiagnostics.RecordRateLimited("VisibleEndpointWatcher.Enumerate", ex);
                continue;
            }
            foreach (var endpoint in active)
            {
                var key = new EndpointKey(flow, endpoint.Id);
                wanted.Add(key);
                if (_entries.ContainsKey(key)) continue;
                Com? volume = null;
                try
                {
                    using var device = devices.Open(endpoint.Id);
                    volume = Endpoints.Activate(device, Endpoints.VolumeInterface);
                    Flow capturedFlow = flow;
                    string capturedId = endpoint.Id;
                    var sink = new Notice(endpointVolume: (percent, muted, context) =>
                        OnEndpointNotify(capturedFlow, capturedId, percent, muted, context));
                    var sub = Subscription.ForEndpoint(volume, sink);
                    _entries.Add(key, new Entry(volume, sub));
                    volume = null;
                }
                catch (COMException ex) { ExceptionDiagnostics.RecordRateLimited("VisibleEndpointWatcher.Attach", ex); }
                finally { volume?.Dispose(); }
            }
        }

        foreach (var key in _entries.Keys.Where(k => !wanted.Contains(k)).ToArray())
        {
            _entries[key].Dispose();
            _entries.Remove(key);
        }
    }

    private void OnEndpointNotify(Flow flow, string endpointId, int percent, bool muted, Guid context)
    {
        if (context == ProductAudio.EventContext || Volatile.Read(ref _disposed)) return;
        try
        {
            onExternalVolume(VolumeUpdate.Endpoint(flow, endpointId, new(percent, muted, 1)));
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.RecordRateLimited("VisibleEndpointWatcher.Notify", ex);
        }
    }

    private void ReleaseAll()
    {
        try { _topology?.Dispose(); }
        catch (Exception ex) { ExceptionDiagnostics.RecordRateLimited("VisibleEndpointWatcher.UnregisterDevices", ex); }
        _topology = null;

        foreach (var entry in _entries.Values) entry.Dispose();
        _entries.Clear();

        _apartment?.Dispose();
        _apartment = null;
    }

    public void Dispose()
    {
        Task pending;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _active = false;
            EnqueueLocked(Work.Stop);
            pending = _worker;
        }
        pending.GetAwaiter().GetResult();
    }
}
