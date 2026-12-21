#if SONICROUTE_PHONE
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using SonicRoute.AirPlay;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.StoreInterop;

namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost
{
    internal BluetoothReceiver? Bluetooth { get; private set; }
}

internal enum BluetoothReceiveState { Disconnected, Connecting, Waiting, Connected, Routing, WindowsPlayback, Failed, Disconnecting }

internal sealed record BluetoothDeviceRow(string Key, string Name, BluetoothReceiveState State, bool Available, bool AutoReconnect)
{
    internal bool Connected => State is BluetoothReceiveState.Connected or BluetoothReceiveState.Routing or BluetoothReceiveState.WindowsPlayback;
    internal bool CanDisconnect => State is not (BluetoothReceiveState.Disconnected or BluetoothReceiveState.Failed);

    internal string StatusLabel => L10n.T(State switch
    {
        BluetoothReceiveState.Connecting => "Bluetooth.Connecting",
        BluetoothReceiveState.Waiting => "Bluetooth.Waiting",
        BluetoothReceiveState.Connected => "Phone.ConnectedStatus",
        BluetoothReceiveState.Routing => "Bluetooth.Routing",
        BluetoothReceiveState.WindowsPlayback => "Bluetooth.WindowsPlayback",
        BluetoothReceiveState.Failed => "Bluetooth.Failed",
        BluetoothReceiveState.Disconnecting => "Bluetooth.Disconnecting",
        _ => "Phone.Disconnected"
    });
}

internal sealed class BluetoothReceiver : IDisposable
{
    private readonly AndroidAudioSettingsStore _settings;
    private readonly string _monitorDirectory;
    private readonly Action _changed;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Task _recovery;
    private Task _discovery = Task.CompletedTask;
    private bool _disposed, _refreshQueued, _refreshPending, _discoverWhileDisabled, _discoveryFailed;

    private sealed class Entry(BluetoothAudioDevice device)
    {
        internal string Id { get; } = device.Id;
        internal string Key { get; } = SourceKey(device.Id);
        internal string Name = device.Name;
        internal bool Available = true;
        internal BluetoothReceiveState State;
        internal CancellationTokenSource? Stop;
        internal Task StopCompletion = Task.CompletedTask;
        internal Task? Worker;
        internal AirPlayAudioOutput? Playback;
    }

    internal BluetoothReceiver(AndroidAudioSettingsStore settings, string dataDirectory, Action changed)
    {
        _settings = settings;
        _monitorDirectory = Path.Combine(dataDirectory, "bluetooth-monitor");
        _changed = changed;
        _recovery = Task.Run(() =>
        {
            if (!IsSupported) return;
            try { BluetoothEndpoints.Recover(_monitorDirectory); }
            catch (Exception error) { ExceptionDiagnostics.Record("Bluetooth.Recovery", error); }
        });
        WasapiRecovery.Resuming += QueueDiscovery;
        QueueDiscovery();
    }

    internal static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);
    internal static string SourceKey(string id) =>
        ExternalAudioPreference.BluetoothPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToUpperInvariant())));

    internal event Action? DevicesChanged;

    private void NotifyChanged()
    {
        DevicesChanged?.Invoke();
        _changed();
    }

    internal bool Enabled => _settings.BluetoothReceiver.Enabled;
    internal bool DiscoveryFailed { get { lock (_gate) return _discoveryFailed; } }

    internal BluetoothDeviceRow[] Devices
    {
        get
        {
            lock (_gate)
                return _devices.Values.Where(e => e.Available || e.Stop != null)
                    .Select(e => new BluetoothDeviceRow(e.Key, e.Name, e.State, e.Available, Preference(e).AutoReconnect))
                    .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }

    internal void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (!IsSupported || _disposed || Enabled == enabled) return;
            _settings.SetBluetoothReceiver(_settings.BluetoothReceiver with { Enabled = enabled });
            if (!enabled)
                foreach (var device in _devices.Values) Cancel(device);
            _discoveryFailed = false;
        }
        QueueDiscovery();
        NotifyChanged();
    }

    internal void QueueDiscovery() => QueueDiscovery(includeDisabled: false);

    internal void RefreshDeviceList() => QueueDiscovery(includeDisabled: true);

    private void QueueDiscovery(bool includeDisabled)
    {
        lock (_gate)
        {
            if (!IsSupported || _disposed || (!Enabled && !includeDisabled)) return;
            _refreshPending = true;
            _discoverWhileDisabled |= includeDisabled;
            if (_refreshQueued) return;
            _refreshQueued = true;
            _discovery = Task.Run(DiscoverAsync);
        }
    }

    private async Task DiscoverAsync()
    {
        await _recovery.ConfigureAwait(false);
        while (true)
        {
            bool includeDisabled;
            lock (_gate)
            {
                if (_disposed || !_refreshPending) { _refreshQueued = false; return; }
                includeDisabled = _discoverWhileDisabled;
                _refreshPending = _discoverWhileDisabled = false;
                if (!Enabled && !includeDisabled) continue;
            }
            BluetoothAudioDevice[] devices;
            try { devices = BluetoothEndpoints.Discover(); }
            catch (Exception ex)
            {
                ExceptionDiagnostics.Record("Bluetooth.Discovery", ex);
                lock (_gate)
                {
                    if (_disposed) continue;
                    _discoveryFailed = true;
                }
                NotifyChanged();
                continue;
            }
            bool changed;
            lock (_gate)
            {
                if (_disposed || (!Enabled && !includeDisabled)) continue;
                changed = _discoveryFailed;
                _discoveryFailed = false;
                var missing = new HashSet<string>(_devices.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var device in devices)
                {
                    missing.Remove(device.Id);
                    if (!_devices.TryGetValue(device.Id, out var entry))
                    {
                        _devices.Add(device.Id, entry = new(device));
                        changed = true;
                    }
                    changed |= !entry.Available || entry.Name != device.Name;
                    entry.Available = true;
                    entry.Name = device.Name;
                    if (!Enabled) continue;
                    _settings.UpdateExternalAudio(entry.Key, p => p.Name == device.Name ? p : p with { Name = device.Name });
                    var saved = Preference(entry);
                    if (saved.AutoReconnect && saved.Resume && entry.Stop == null)
                    {
                        Start(entry);
                        changed = true;
                    }
                }
                foreach (string id in missing)
                {
                    var entry = _devices[id];
                    changed |= entry.Available;
                    entry.Available = false;
                    Cancel(entry);
                    if (entry.Stop == null) _devices.Remove(id);
                }
            }
            if (changed) NotifyChanged();
        }
    }

    private Entry? Find(string key) => _devices.Values.FirstOrDefault(e => e.Key == key);

    internal string? DeviceName(string key)
    {
        lock (_gate) return Find(key)?.Name;
    }

    private BluetoothDevicePreference Preference(Entry entry) =>
        _settings.BluetoothReceiver.Devices.FirstOrDefault(d => string.Equals(d.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
        ?? new(entry.Id, AutoReconnect: true, Resume: false);

    private void Remember(Entry entry, bool? auto = null, bool? resume = null)
    {
        var configuration = _settings.BluetoothReceiver;
        var saved = Preference(entry);
        var next = saved with { AutoReconnect = auto ?? saved.AutoReconnect, Resume = resume ?? saved.Resume };
        if (saved == next) return;
        _settings.SetBluetoothReceiver(configuration with
        {
            Devices = [.. configuration.Devices.Where(d => !string.Equals(d.Id, entry.Id, StringComparison.OrdinalIgnoreCase)), next]
        });
    }

    internal void ToggleReconnect(string key)
    {
        lock (_gate)
        {
            if (_disposed || !Enabled || Find(key) is not { } entry) return;
            SetAutoReconnectLocked(entry, !Preference(entry).AutoReconnect);
        }
        NotifyChanged();
    }

    internal bool SetAutoReconnect(string key, bool autoReconnect)
    {
        lock (_gate)
        {
            if (_disposed || !Enabled || Find(key) is not { } entry) return false;
            SetAutoReconnectLocked(entry, autoReconnect);
        }
        NotifyChanged();
        return true;
    }

    private void SetAutoReconnectLocked(Entry entry, bool autoReconnect)
    {
        var saved = Preference(entry);
        if (saved.AutoReconnect == autoReconnect) return;
        Remember(entry, auto: autoReconnect);
        if (entry.Available && saved.Resume && autoReconnect && entry.Stop == null) Start(entry);
        else if (!autoReconnect && entry.State == BluetoothReceiveState.Waiting) Cancel(entry);
    }

    internal void Connect(string key)
    {
        lock (_gate)
        {
            if (_disposed || !Enabled || Find(key) is not { Available: true, Stop: null } entry) return;
            Remember(entry, resume: true);
            Start(entry);
        }
        NotifyChanged();
    }

    internal async Task DisconnectAsync(string key, bool hideSource = false)
    {
        Task ending = Task.CompletedTask;
        lock (_gate)
        {
            if (Find(key) is { } entry)
            {
                Remember(entry, resume: false);
                Cancel(entry);
                ending = entry.Worker ?? Task.CompletedTask;
            }
        }
        NotifyChanged();
        await ending.ConfigureAwait(false);
        if (!hideSource) return;
        lock (_gate)
            if (Find(key) is not { } current || !Preference(current).Resume) _settings.StopExternalAudio(key);
        NotifyChanged();
    }

    private void Start(Entry entry)
    {
        var stop = entry.Stop = new CancellationTokenSource();
        entry.StopCompletion = Task.CompletedTask;
        entry.State = BluetoothReceiveState.Connecting;
        entry.Worker = Task.Run(() => ConnectAsync(entry, stop));
    }

    private static void Cancel(Entry entry)
    {
        if (entry.Stop is not { IsCancellationRequested: false } stop) return;
        entry.State = BluetoothReceiveState.Disconnecting;
        entry.StopCompletion = stop.CancelAsync();
    }

    private bool BeginRetryWait(Entry entry)
    {
        lock (_gate)
        {
            // Publish Waiting under the same lock as disabling auto-reconnect.
            if (_disposed || !Enabled || !entry.Available || entry.Stop?.IsCancellationRequested != false
                || Preference(entry) is not { Resume: true, AutoReconnect: true }) return false;
            entry.State = BluetoothReceiveState.Waiting;
        }
        NotifyChanged();
        return true;
    }

    private void SetState(Entry entry, BluetoothReceiveState state, CancellationToken token)
    {
        lock (_gate)
        {
            if (_disposed || token.IsCancellationRequested || entry.Stop?.IsCancellationRequested != false || entry.State == state) return;
            entry.State = state;
        }
        NotifyChanged();
    }

    private async Task ConnectAsync(Entry entry, CancellationTokenSource stop)
    {
        var token = stop.Token;
        int attempts = 0;
        bool failed = false;
        try
        {
            await _recovery.ConfigureAwait(false);
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return;
            while (!token.IsCancellationRequested)
            {
                SetState(entry, BluetoothReceiveState.Connecting, token);
                using var changed = new SemaphoreSlim(0, 1);
                void Signal()
                {
                    try { changed.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }
                try
                {
                    using var playback = BluetoothPlayback.TryCreate(entry.Id, Signal)
                        ?? throw new InvalidOperationException("Windows could not create an A2DP playback connection for this device.");
                    using (var setup = ConnectionDeadline(token))
                    {
                        await playback.StartAsync(setup.Token).ConfigureAwait(false);
                    }
                    while (!playback.IsOpen)
                    {
                        bool opened = false;
                        using (var setup = ConnectionDeadline(token))
                        {
                            try { opened = await playback.OpenAsync(setup.Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested && setup.IsCancellationRequested) { }
                        }
                        if (opened || playback.IsOpen) break;
                        failed = true;
                        if (!BeginRetryWait(entry)) return;
                        changed.Wait(0); // Ignore the previous Open's notification before waiting for a new one.
                        if (!playback.IsOpen) await changed.WaitAsync(RetryDelay(attempts++), token).ConfigureAwait(false);
                        if (!playback.IsOpen) SetState(entry, BluetoothReceiveState.Connecting, token);
                    }
                    attempts = 0;
                    failed = false;
                    SetState(entry, BluetoothReceiveState.Connected, token);
                    using var routeStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var routing = Task.Factory.StartNew(() => Route(entry, routeStop.Token), CancellationToken.None,
                        TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    try
                    {
                        while (playback.IsOpen) await changed.WaitAsync(token).ConfigureAwait(false);
                    }
                    finally
                    {
                        var stopping = routeStop.CancelAsync();
                        SetState(entry, BluetoothReceiveState.Disconnecting, token);
                        await stopping.ConfigureAwait(false);
                        await routing.ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    failed = true;
                    if (attempts == 0) ExceptionDiagnostics.Record("Bluetooth.Connection", ex);
                }
                if (!BeginRetryWait(entry)) break;
                await Task.Delay(RetryDelay(attempts++), token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ExceptionDiagnostics.Record("Bluetooth.Connection", ex);
        }
        finally
        {
            Task cancellation;
            lock (_gate)
            {
                cancellation = entry.StopCompletion;
                entry.Stop = null;
                entry.Worker = null;
                entry.State = failed && !token.IsCancellationRequested ? BluetoothReceiveState.Failed : BluetoothReceiveState.Disconnected;
                if (!entry.Available) _devices.Remove(entry.Id);
                else if (token.IsCancellationRequested && !_disposed && Enabled && Preference(entry) is { AutoReconnect: true, Resume: true })
                    Start(entry);
            }
            try { await cancellation.ConfigureAwait(false); }
            catch (Exception error) { ExceptionDiagnostics.Record("Bluetooth.Cancellation", error); }
            finally { stop.Dispose(); }
            NotifyChanged();
        }
    }

    private static CancellationTokenSource ConnectionDeadline(CancellationToken token)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(18));
        return deadline;
    }

    private static TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromSeconds(attempt switch { 0 => 2, 1 => 6, 2 => 15, 3 => 30, _ => 60 });

    private void Route(Entry entry, CancellationToken token)
    {
        try
        {
            using var wake = new AutoResetEvent(false);
            using var registryWake = new AutoResetEvent(false);
            using var captureRegistry = BluetoothEndpoints.OpenCaptureRegistry();
            bool watchRegistry = captureRegistry != null && BluetoothEndpoints.WatchCaptureRegistry(captureRegistry, registryWake);
            using var notifications = DeviceNotificationHub.Subscribe(new CaptureChanges(wake));
            while (!token.IsCancellationRequested)
            {
                for (int attempt = 0; attempt < 4 && !token.IsCancellationRequested; attempt++)
                {
                    long routedAt = 0;
                    try
                    {
                        if (BluetoothEndpoints.FindCaptureId(entry.Id) is { } captureId)
                        {
                            Render(entry, captureId, token, ref routedAt);
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (routedAt != 0 && Stopwatch.GetElapsedTime(routedAt) >= TimeSpan.FromSeconds(5)) attempt = 0;
                        if (!token.IsCancellationRequested && attempt == 3) ExceptionDiagnostics.Record("Bluetooth.Routing", ex);
                    }
                    if (attempt < 3) token.WaitHandle.WaitOne(300 << attempt);
                }
                SetState(entry, BluetoothReceiveState.WindowsPlayback, token);
                int signaled = WaitHandle.WaitAny(watchRegistry ? [token.WaitHandle, wake, registryWake] : [token.WaitHandle, wake]);
                if (signaled == 2) watchRegistry = BluetoothEndpoints.WatchCaptureRegistry(captureRegistry!, registryWake);
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ExceptionDiagnostics.Record("Bluetooth.CaptureNotifications", ex);
            SetState(entry, BluetoothReceiveState.WindowsPlayback, token);
        }
    }

    private void Render(Entry entry, string captureId, CancellationToken token, ref long routedAt)
    {
        using var mta = new MtaScope();
        using var endpoints = new Endpoints();
        using var endpoint = endpoints.Open(captureId);
        BluetoothEndpoints.Verify(endpoint, entry.Id);
        using var capture = new BluetoothCapture(endpoint);
        capture.Start();
        token.ThrowIfCancellationRequested();
        using var monitor = BluetoothEndpoints.Isolate(endpoint, captureId, entry.Id, _monitorDirectory);
        var sessionId = Guid.ParseExact(entry.Key.AsSpan(ExternalAudioPreference.BluetoothPrefix.Length, 32), "N");
        using var renderStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var renderGate = new object();
        Task? stopping = null;
        void RequestRenderStop()
        {
            lock (renderGate) stopping ??= renderStop.CancelAsync();
        }
        using var captureNotifications = DeviceNotificationHub.Subscribe(new CaptureChanges(captureId, RequestRenderStop));
        var output = new AirPlayAudioOutput(entry.Name, _changed, RequestRenderStop,
            (pcm, id, stop) => id != null && AndroidOutputIdentity.IsPhoneOutput(id)
                ? PcRoutingApi.CreatePhonePcmPlayer(pcm, id, stop)
                : new WasapiPcmPlayer(pcm, id, sessionId),
            DefaultOutputNotifications.Subscribe, renderStop.Token, _settings, entry.Key,
            static outputs => ExternalAudioBridge.ResolveAvailableOutputs(outputs
                .Where(id => id != AndroidAudioSession.SourcePhoneOutputId).ToArray()),
            ExternalAudioBridge.ResolveSavedMirrorGain, AudioGroups.ExternalLevel);
        try
        {
            output.StartConfirmedAsync(renderStop.Token).GetAwaiter().GetResult();
            renderStop.Token.ThrowIfCancellationRequested();
            lock (_gate) entry.Playback = output;
            SetState(entry, BluetoothReceiveState.Routing, token);
            routedAt = Stopwatch.GetTimestamp();
            capture.Pump(output, renderStop.Token);
            if (!token.IsCancellationRequested) throw new IOException("The Bluetooth renderer stopped.");
        }
        finally
        {
            lock (_gate) entry.Playback = null;
            RequestRenderStop();
            try { output.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            finally { stopping!.GetAwaiter().GetResult(); }
            SetState(entry, BluetoothReceiveState.Connected, token);
            NotifyChanged();
        }
    }

    private sealed class CaptureChanges : IDeviceNotifications
    {
        private readonly AutoResetEvent? _available;
        private readonly string? _endpoint;
        private readonly Action? _stop;

        internal CaptureChanges(AutoResetEvent available) => _available = available;
        internal CaptureChanges(string endpoint, Action stop) { _endpoint = endpoint; _stop = stop; }

        private int Changed(nint id, bool active)
        {
            string? endpoint = Marshal.PtrToStringUni(id);
            try
            {
                if (active && endpoint?.StartsWith(BluetoothEndpoints.CaptureIdPrefix, StringComparison.OrdinalIgnoreCase) == true)
                    _available?.Set();
                else if (!active && string.Equals(_endpoint, endpoint, StringComparison.OrdinalIgnoreCase))
                    _stop?.Invoke();
            }
            catch (ObjectDisposedException) { }
            return 0;
        }

        public int OnDeviceStateChanged(nint id, uint state) => Changed(id, (state & 15) == 1);
        public int OnDeviceAdded(nint id) => Changed(id, active: true);
        public int OnDeviceRemoved(nint id) => Changed(id, active: false);
        public int OnDefaultDeviceChanged(int flow, int role, nint id) => 0;
        public int OnPropertyValueChanged(nint id, PropertyKey key) => 0;
    }

    private static AirPlayAudioOutput? LivePlayback(Entry entry) =>
        entry.State == BluetoothReceiveState.Routing && entry.Stop?.IsCancellationRequested == false
            ? entry.Playback : null;

    internal AirPlayAudioOutput? PlaybackFor(string key)
    {
        lock (_gate)
            return Find(key) is { } entry ? LivePlayback(entry) : null;
    }

    internal Task PhoneRemovedAsync(AndroidDevice device)
    {
        AirPlayAudioOutput[] outputs;
        lock (_gate) outputs = _devices.Values.Select(entry => entry.Playback).OfType<AirPlayAudioOutput>().ToArray();
        return Task.WhenAll(outputs.Select(output => output.PhoneRemovedAsync(device)));
    }

    internal void AppendLiveCards(List<AudioAppInfo> result)
    {
        lock (_gate)
        {
            foreach (var entry in _devices.Values)
            {
                if (LivePlayback(entry) == null) continue;
                result.Add(new()
                {
                    ProcessId = 0, ExternalSourceId = entry.Key, ExternalPreferenceKey = entry.Key,
                    ProcessName = entry.Key, DisplayName = entry.Name, SourceLabel = L10n.T("Bluetooth.Tab"),
                    HasActiveSession = true,
                });
            }
        }
    }

    public void Dispose()
    {
        WasapiRecovery.Resuming -= QueueDiscovery;
        Task[] workers;
        lock (_gate)
        {
            _disposed = true;
            foreach (var entry in _devices.Values) Cancel(entry);
            workers = _devices.Values.Select(e => e.Worker).OfType<Task>().Append(_discovery).ToArray();
        }
        Task.WhenAll(workers.Append(_recovery)).GetAwaiter().GetResult();
    }
}
#endif
