using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product;

namespace SonicRoute;

internal sealed class PlaybackSessionWatch : IDisposable
{
    private IDisposable? _topology;
    private readonly Dictionary<string,SessionCreationWatch> _devices = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _render = new(StringComparer.OrdinalIgnoreCase);
    internal bool IsAvailable(string id) => PcRoutingApi.IsSystemDefault(id) ? _render.Count != 0 : _render.Contains(id);
    private readonly AudioTopologyService.Recovery _retry = new(AppPlaybackRestore.RefreshDevices);
    private AudioTopologyService.Recovery? _scanRetry;
    internal bool Ready { get; private set; }

    // A successful endpoint refresh does not imply a complete session scan.
    internal void ReportScan(bool complete)
    {
        if (!complete) _scanRetry ??= new(AppPlaybackRestore.EnsureWatchingActiveIdentities);
        _scanRetry?.Report(complete);
    }

    internal void RefreshDevices()
    {
        Ready = false;
        try
        {
            _topology ??= ProductAudio.WatchDevices(AppPlaybackRestore.RefreshDevices);
            Ready = Reconcile();
        }
        catch (COMException ex) { ExceptionDiagnostics.RecordRateLimited("PlaybackRestore.Devices", ex); }
        if (!Ready) _retry.Report(false);
    }

    private bool Reconcile()
    {
        using var mta = new MtaScope();
        using var endpoints = new Endpoints();
        var snapshot = AudioTopologyService.Read(Flow.Render, endpoints);
        if (!snapshot.Current) return false;
        var render = snapshot.Items.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(render, StringComparer.OrdinalIgnoreCase);
        if (PcRoutingApi.Groups?.NeedsWatch == true)
            active.UnionWith(AudioTopologyService.Read(Flow.Capture, endpoints).RequireComplete().Select(d => d.Id));
        bool complete = true;
        foreach (string id in active)
        {
            if (_devices.ContainsKey(id)) continue;
            try
            {
                using var device = endpoints.Open(id);
                _devices.Add(id, new SessionCreationWatch(device, AppPlaybackRestore.SessionCreated));
            }
            catch (COMException ex) { complete = false; ExceptionDiagnostics.Record("PlaybackRestore.Endpoint", ex); }
        }
        if (!snapshot.Current) return false;
        // One unsupported endpoint must not disable working playback devices.
        render.IntersectWith(_devices.Keys);
        _render = render;
        foreach (string id in _devices.Keys.Where(id => !active.Contains(id)).ToArray()) Remove(id);
        _retry.Report(complete);
        return true;
    }
    private void Remove(string id)
    {
        if (!_devices.Remove(id, out var registration)) return;
        try { registration.Dispose(); }
        catch (COMException ex) { ExceptionDiagnostics.Record("PlaybackRestore.Unregister", ex); }
    }
    public void Dispose()
    {
        _retry.Dispose();
        _scanRetry?.Dispose();
        using var mta = new MtaScope();
        try { foreach (string id in _devices.Keys.ToArray()) Remove(id); }
        finally { _topology?.Dispose(); }
    }
}
