using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed class WindowsLink : IAsyncDisposable
{
    private readonly string _directory, _path;
    private readonly object _settingsGate = new();
    private readonly object _captureGate = new();
    private int _activeCaptures;
    private bool _systemExclusive;
    private readonly SemaphoreSlim _changes = new(1, 1);
    private volatile WindowsLinkSettings _settings;
    private volatile Network? _network;
    private int _closed;
    private readonly ConcurrentDictionary<string, WindowsLinkReceive> _sources = new(StringComparer.Ordinal);
    internal WindowsLinkCatalog Catalog { get; }
    internal WindowsLinkFiles Files { get; }
    internal AndroidAudioSettingsStore? AudioPreferences { get; }
    internal event Action? DevicesChanged;
    internal event Action? SourcesChanged;
    internal event Action? PairingRequested;
    internal event Action? RelayOfferReceived;

    internal IDisposable? ReserveCapture(bool systemExclusive)
    {
        lock (_captureGate)
        {
            if (_systemExclusive || systemExclusive && _activeCaptures != 0) return null;
            _systemExclusive = systemExclusive;
            _activeCaptures++;
            return new CaptureReservation(this);
        }
    }

    private sealed class CaptureReservation(WindowsLink link) : IDisposable
    {
        public void Dispose()
        {
            lock (link._captureGate)
            {
                link._systemExclusive = false;
                link._activeCaptures--;
            }
        }
    }

    internal WindowsLink(string directory, ProductAudio audio, AppConfig config, AndroidAudioSettingsStore? audioPreferences = null)
    {
        _directory = directory;
        _path = Path.Combine(directory, "windows-link.json");
        _settings = WindowsLinkProtocol.Load(_path);
        AudioPreferences = audioPreferences;
        Catalog = new(audio, config);
        Files = new(this);
        ProcessLoopbackSupport.AvailabilityChanged += CaptureAvailabilityChanged;
    }

    private void CaptureAvailabilityChanged(bool excludeProcessTree)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        Catalog.CaptureAvailabilityChanged();
        if (Listening) NotifyDevices();
    }

    internal bool Enabled => _settings.Enabled;
    internal bool FileSharingEnabled => _settings.FileSharingEnabled;
    internal string[] SharedFolders => _settings.SharedFolders ?? [];
    internal string? RelayEndpoint => _settings.RelayEndpoint;
    internal string? RelayCertFingerprint => _settings.RelayCertFingerprint;
    internal bool RelayConfigured => !string.IsNullOrEmpty(_settings.RelayEndpoint) && !string.IsNullOrEmpty(_settings.RelayToken);
    internal WindowsLinkRelayHealth RelayHealth => _network?.RelayHealth ?? (RelayConfigured ? WindowsLinkRelayHealth.Idle : WindowsLinkRelayHealth.Unconfigured);
    internal WindowsLinkPendingRelayOffer? RelayOffer => _network?.RelayOffer;

    internal string? FormatRelayConnectionUri()
    {
        var current = _settings;
        if (!WindowsLinkRelayTransport.IsValidEndpoint(current.RelayEndpoint) ||
            !WindowsLinkRelayTransport.IsValidToken(current.RelayToken) ||
            (current.RelayCertFingerprint != null && !WindowsLinkRelayTransport.IsValidFingerprint(current.RelayCertFingerprint)))
            return null;
        return WindowsLinkRelayTransport.FormatConnectionUri(current.RelayEndpoint!, current.RelayToken!, current.RelayCertFingerprint);
    }

    internal Task<WindowsLinkRelayProbeResult> ProbeRelayAsync(string endpoint, string? token, string? certFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        if (!WindowsLinkRelayTransport.TryNormalizeEndpoint(endpoint, out string canonical))
            throw new FormatException("Expected a relay hostname:port or [IPv6]:port.");
        var current = _settings;
        if (token == null && canonical == current.RelayEndpoint) token = current.RelayToken;
        if (!WindowsLinkRelayTransport.TryNormalizeFingerprint(certFingerprint, out string? normalizedFp))
            throw new FormatException("Expected a 64-character SHA-256 certificate fingerprint.");
        WindowsLinkRelayTransport.Validate(canonical, token ?? "", normalizedFp);
        return WindowsLinkRelayTransport.ProbeAsync(canonical, token!, normalizedFp, cancellationToken);
    }

    internal WindowsLinkRelayConfig? CurrentRelayConfig()
    {
        var current = _settings;
        return WindowsLinkRelayTransport.IsValidEndpoint(current.RelayEndpoint)
            && WindowsLinkRelayTransport.IsValidToken(current.RelayToken)
            && (current.RelayCertFingerprint == null || WindowsLinkRelayTransport.IsValidFingerprint(current.RelayCertFingerprint))
            ? new WindowsLinkRelayConfig(current.RelayEndpoint!, current.RelayToken!, current.RelayCertFingerprint)
            : null;
    }

    // Hot-reload relay listeners without tearing down active direct LAN sessions.
    // Never reuse an old server's secret or certificate pin for a different endpoint.
    internal async Task SetRelayAsync(string? endpoint, string? token, string? certFingerprint = null, bool keepExistingFingerprint = false)
    {
        await _changes.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            endpoint = string.IsNullOrWhiteSpace(endpoint) ? null : endpoint.Trim();
            var current = _settings;
            string? canonical = null;
            string? normalizedFp = null;
            if (endpoint == null)
            {
                token = null;
                normalizedFp = null;
            }
            else
            {
                if (!WindowsLinkRelayTransport.TryNormalizeEndpoint(endpoint, out canonical))
                    throw new FormatException("Expected a relay hostname:port or [IPv6]:port.");
                bool sameEndpoint = canonical == current.RelayEndpoint;
                if (token == null && sameEndpoint) token = current.RelayToken;
                else if (token != null) token = token.Trim();
                if (keepExistingFingerprint && sameEndpoint) normalizedFp = current.RelayCertFingerprint;
                else if (!WindowsLinkRelayTransport.TryNormalizeFingerprint(certFingerprint, out normalizedFp))
                    throw new FormatException("Expected a 64-character SHA-256 certificate fingerprint.");
                WindowsLinkRelayTransport.Validate(canonical, token ?? "", normalizedFp);
            }
            bool same = canonical == current.RelayEndpoint
                && token == current.RelayToken
                && normalizedFp == current.RelayCertFingerprint;
            if (same && (!Enabled || Listening)) return;
            if (!same) Change(value => value with { RelayEndpoint = canonical, RelayToken = token, RelayCertFingerprint = normalizedFp });
            if (Enabled)
            {
                if (_network is { } running)
                {
                    await running.UpdateRelayAsync(CurrentRelayConfig()).ConfigureAwait(false);
                }
                else
                {
                    var next = new Network(this);
                    _network = next;
                    next.Start();
                }
            }
        }
        finally { _changes.Release(); DevicesChanged?.Invoke(); }
    }

    internal sealed record WindowsLinkRelaySyncSummary(int Accepted, int Declined, int Busy, int Unsupported, int Failed, string? SinglePeerName)
    {
        internal int Total => Accepted + Declined + Busy + Unsupported + Failed;
    }

    internal async Task<WindowsLinkRelaySyncSummary> SyncRelayToPeersAsync(CancellationToken cancellationToken = default)
    {
        var config = CurrentRelayConfig() ?? throw new InvalidOperationException("Relay is not configured.");
        var network = _network ?? throw new IOException("Windows Link is off.");
        var connected = network.ConnectedPeers();
        if (connected.Length == 0) return new(0, 0, 0, 0, 0, null);
        var offer = new WindowsLinkRelayOffer(config.Endpoint, config.Token, config.CertificateFingerprint);
        string? singleName = connected.Length == 1 ? connected[0].Name : null;
        int accepted = 0, declined = 0, busy = 0, unsupported = 0, failed = 0;
        var tasks = new List<Task<WindowsLinkRelayOfferResult>>();
        foreach (var peer in connected)
        {
            if (!peer.RemoteSupportsRelaySync) { unsupported++; continue; }
            tasks.Add(SendOneAsync(peer, offer, cancellationToken));
        }
        foreach (var result in await Task.WhenAll(tasks).ConfigureAwait(false))
        {
            switch (result)
            {
                case WindowsLinkRelayOfferResult.Accepted: accepted++; break;
                case WindowsLinkRelayOfferResult.Declined: declined++; break;
                case WindowsLinkRelayOfferResult.Busy: busy++; break;
                default: failed++; break;
            }
        }
        return new(accepted, declined, busy, unsupported, failed, singleName);

        static async Task<WindowsLinkRelayOfferResult> SendOneAsync(WindowsLinkPeer peer, WindowsLinkRelayOffer offer, CancellationToken ct)
        {
            try { return await peer.SendRelayOfferAsync(offer, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return (WindowsLinkRelayOfferResult)255; }
        }
    }

    internal bool Listening => _network != null;
    internal string Name => _settings.Name;
    internal WindowsLinkPairing? Pairing => _network?.Pairing;
    internal WindowsLinkCandidate[] Nearby => _network?.Nearby() ?? [];
    internal WindowsLinkDevice[] Devices
    {
        get
        {
            var network = _network;
            return _settings.Trusted.Select(peer => new WindowsLinkDevice(peer.Id, peer.Name,
                network?.Connected(peer.Id) switch
                {
                    { Relayed: true } => WindowsLinkRoute.Relay,
                    not null => WindowsLinkRoute.Lan,
                    _ => WindowsLinkRoute.None,
                }, peer.Paused)).ToArray();
        }
    }
    internal WindowsLinkPeer? Connected(string id) => _network?.Connected(id);
    internal IEnumerable<WindowsLinkReceive> Sources => _sources.Values.Where(source => source.IsActive);
    internal Task PhoneRemovedAsync(AndroidDevice device) =>
        Task.WhenAll(Sources.Select(source => source.Playback.PhoneRemovedAsync(device)));

    internal WindowsLinkReceive? FindSource(string? id)
    {
        const int streamSuffixLength = 33; // ':' and a 32-digit stream ID
        if (id == null || id.Length <= streamSuffixLength || !id.StartsWith(WindowsLinkReceive.Prefix, StringComparison.Ordinal))
            return null;
        var key = id.AsSpan(0, id.Length - streamSuffixLength);
        return _sources.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(key, out var source) &&
            source.IsActive && source.Id == id ? source : null;
    }

    internal bool ReserveSource(WindowsLinkReceive source) => _sources.TryAdd(source.PreferenceKey, source);
    internal void ReleaseSource(WindowsLinkReceive source)
    {
        lock (CaptureForwardGainPreferences.Gate)
            _sources.TryRemove(KeyValuePair.Create(source.PreferenceKey, source));
    }

    internal async Task RestoreAsync()
    {
        if (!Enabled) return;
        try { await SetEnabledAsync(true).ConfigureAwait(false); }
        catch (Exception error) { ExceptionDiagnostics.Record("WindowsLink.Listen", error); DevicesChanged?.Invoke(); }
    }

    internal async Task SetEnabledAsync(bool enabled)
    {
        await _changes.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            if (enabled && _network == null)
            {
                var next = new Network(this);
                try { Change(settings => settings with { Enabled = true }); }
                catch { await next.DisposeAsync().ConfigureAwait(false); throw; }
                _network = next;
                next.Start();
            }
            else if (!enabled && Enabled)
            {
                Change(settings => settings with { Enabled = false });
                var previous = Interlocked.Exchange(ref _network, null);
                if (previous != null) await previous.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally { _changes.Release(); DevicesChanged?.Invoke(); }
    }

    internal void Rename(string name)
    {
        string label = WindowsLinkProtocol.Name(name);
        Change(settings => settings with { Name = label });
        _network?.WakeDiscovery();
        DevicesChanged?.Invoke();
    }

    internal Task FindAsync() => _network?.FindAsync() ?? Task.CompletedTask;

    internal async Task PairAsync(string id)
    {
        var network = _network ?? throw new IOException("Windows Link is off.");
        if (FindTrust(id) != null) throw new InvalidOperationException("The device is already paired.");
        try { await network.DialAsync(id, pair: true).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException &&
            network.Claimed(id) is { Outgoing: false } alternate)
        {
            await alternate.Established.WaitAsync(TimeSpan.FromSeconds(96), network.Token).ConfigureAwait(false);
        }
    }

    internal async Task ConnectAsync(string id)
    {
        if (FindTrust(id) == null) throw new InvalidOperationException("The device is not paired.");
        SetPaused(id, false);
        var network = _network ?? throw new IOException("Windows Link is off.");
        network.AllowReconnect(id);
        if (network.Connected(id) != null) return;
        if (network.FindCandidate(id) == null) await network.FindAsync().ConfigureAwait(false);
        await network.DialAsync(id, pair: false).ConfigureAwait(false);
    }

    internal async Task DisconnectAsync(string id)
    {
        SetPaused(id, true);
        var peer = _network?.Claimed(id);
        peer?.StopFiles();
        Files.PeerClosed(id);
        if (peer != null)
            await peer.CloseAsync(WindowsLinkMessage.Disconnect).ConfigureAwait(false);
        DevicesChanged?.Invoke();
    }

    internal async Task ForgetAsync(string id)
    {
        Change(settings => settings with { Trusted = settings.Trusted.Where(peer => peer.Id != id).ToArray() });
        var peer = _network?.Claimed(id);
        peer?.StopFiles();
        Files.PeerClosed(id);
        if (peer != null)
            await peer.CloseAsync(WindowsLinkMessage.Revoke).ConfigureAwait(false);
        _network?.WakeRelay();
        DevicesChanged?.Invoke();
    }

    private void SetPaused(string id, bool paused)
    {
        Change(settings => settings with { Trusted = settings.Trusted.Select(peer => peer.Id == id ? peer with { Paused = paused } : peer).ToArray() });
        _network?.WakeRelay();
        DevicesChanged?.Invoke();
    }

    internal WindowsLinkTrust? FindTrust(string id) => _settings.Trusted.FirstOrDefault(peer => peer.Id == id);

    internal void SavePeer(string id, string name, bool pairing)
    {
        Change(settings =>
        {
            var previous = settings.Trusted.FirstOrDefault(peer => peer.Id == id);
            if (!settings.Enabled || previous?.Paused == true || previous == null &&
                (!pairing || settings.Trusted.Length >= WindowsLinkProtocol.MaxPeers))
                throw new IOException("Windows Link trust changed.");
            if (previous?.Name == name) return settings;
            return settings with { Trusted = [.. settings.Trusted.Where(peer => peer.Id != id), (previous ?? new(id, name)) with { Name = name }] };
        });
        _network?.WakeRelay();
        DevicesChanged?.Invoke();
    }

    internal void Revoked(string id)
    {
        Change(settings => settings with { Trusted = settings.Trusted.Where(peer => peer.Id != id).ToArray() });
        _network?.Claimed(id)?.StopFiles();
        Files.PeerClosed(id);
        _network?.WakeRelay();
        DevicesChanged?.Invoke();
    }

    internal void SetFileSharingEnabled(bool enabled)
    {
        Change(settings => settings.FileSharingEnabled == enabled ? settings : settings with { FileSharingEnabled = enabled });
        if (_network is { } running)
        {
            foreach (var peer in running.ConnectedPeers())
            {
                if (!enabled) Files.Transfers.Cancel(peer.Id);
                peer.NotifyFileSettings();
            }
        }
        DevicesChanged?.Invoke();
        Files.NotifyChanged();
    }

    internal void AddSharedFolder(string path)
    {
        string normalized = WindowsFileTree.SharedFolder(path);
        using (var folder = WindowsFileTree.OpenRoot(normalized, write: false))
            _ = WindowsFileTree.VerifyShare(folder.Handle, normalized);
        Change(settings =>
        {
            var existing = settings.SharedFolders ?? [];
            if (existing.Any(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase))) return settings;
            if (existing.Length >= WindowsLinkProtocol.MaxSharedFolders)
                throw new WindowsFileException(WindowsFileError.Limit);
            return settings with { SharedFolders = [.. existing, normalized] };
        });
        NotifyAllPeersFileSettings();
        DevicesChanged?.Invoke();
        Files.NotifyChanged();
    }

    internal void RemoveSharedFolder(string path)
    {
        Change(settings =>
        {
            var existing = settings.SharedFolders ?? [];
            var next = existing.Where(item => !string.Equals(item, path, StringComparison.OrdinalIgnoreCase)).ToArray();
            return next.Length == existing.Length ? settings : settings with { SharedFolders = next };
        });
        NotifyAllPeersFileSettings();
        DevicesChanged?.Invoke();
        Files.NotifyChanged();
    }

    private void NotifyAllPeersFileSettings()
    {
        if (_network is not { } running) return;
        foreach (var peer in running.ConnectedPeers()) peer.NotifyFileSettings();
    }

    internal void SetFileReceiveFolder(string id, string path) =>
        Change(settings =>
        {
            var found = settings.Trusted.FirstOrDefault(peer => peer.Id == id)
                ?? throw new WindowsFileException(WindowsFileError.Disconnected);
            if (found.ReceiveFolder == path) return settings;
            return settings with { Trusted = settings.Trusted.Select(peer => peer == found ? peer with { ReceiveFolder = path } : peer).ToArray() };
        });

    private void Change(Func<WindowsLinkSettings, WindowsLinkSettings> update)
    {
        lock (_settingsGate)
        {
            var next = update(_settings);
            if (next == _settings) return;
            Directory.CreateDirectory(_directory);
            AtomicFile.WriteAllBytes(_path, WindowsLinkProtocol.SerializeSettings(next));
            _settings = next;
        }
    }

    internal void NotifySources() => SourcesChanged?.Invoke();
    private void NotifyDevices() => DevicesChanged?.Invoke();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        ProcessLoopbackSupport.AvailabilityChanged -= CaptureAvailabilityChanged;
        await _changes.WaitAsync().ConfigureAwait(false);
        try
        {
            var previous = Interlocked.Exchange(ref _network, null);
            if (previous != null) await previous.DisposeAsync().ConfigureAwait(false);
            await Files.CloseAsync().ConfigureAwait(false);
            await Catalog.DisposeAsync().ConfigureAwait(false);
        }
        finally { _changes.Release(); }
    }

    internal sealed class Network : IAsyncDisposable
    {
        private const int MaxNearby = 64;
        private static readonly int ConnectionBudget = Math.Clamp(Environment.ProcessorCount * 8, 32, 512);
        private readonly WindowsLink _owner;
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly TcpListener _listener;
        private readonly UdpClient _discovery = new(AddressFamily.InterNetwork);
        private readonly SrapIdentity _identity;
        private readonly SemaphoreSlim _wake = new(0, 1);
        private readonly SemaphoreSlim _relayWake = new(0, 1);
        private readonly SemaphoreSlim _search = new(1, 1);
        private readonly Dictionary<string, (WindowsLinkCandidate Device, long Seen)> _nearby = new(StringComparer.Ordinal);
        private readonly Dictionary<string, WindowsLinkPeer> _peers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DialAttempt> _dials = new(StringComparer.Ordinal);
        private readonly HashSet<string> _remotePaused = new(StringComparer.Ordinal);
        private readonly HashSet<Task> _connections = [];
        private readonly HashSet<Task> _relayConnections = [];
        private volatile Subnet[] _subnets = ReadSubnets();
        private WindowsLinkPeer? _pairingPeer;
        private WindowsLinkPairing? _pairing;
        private WindowsLinkPeer? _relayOfferPeer;
        private WindowsLinkPendingRelayOffer? _relayOffer;
        private int _port;
        private bool _closing;
        private Task _accept = Task.CompletedTask, _advertise = Task.CompletedTask, _recover = Task.CompletedTask, _relay = Task.CompletedTask;
        private CancellationTokenSource? _relayStop;
        private volatile WindowsLinkRelayConfig? _relayConfig;
        private volatile WindowsLinkRelayHealth _relayHealth;
        private bool RelayEnabled => _relayConfig != null;

        // Access the candidate set and wakeup only under _gate. The dial worker owns all cancellation.
        private sealed class DialAttempt
        {
            private const int MaxLanAttempts = 2;
            internal readonly TaskCompletionSource Connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly HashSet<IPEndPoint> TriedLan = [];
            internal TaskCompletionSource? RouteChanged;

            internal bool CanTryLan(WindowsLinkCandidate? candidate) => candidate != null &&
                TriedLan.Count < MaxLanAttempts && !TriedLan.Contains(candidate.Endpoint);
        }

        internal Network(WindowsLink owner)
        {
            _owner = owner;
            _relayConfig = owner.CurrentRelayConfig();
            _relayHealth = _relayConfig != null ? WindowsLinkRelayHealth.Idle : WindowsLinkRelayHealth.Unconfigured;
            Token = _stop.Token;
            TcpListener? listener = null;
            try
            {
                _listener = listener = StartListener();
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _discovery.Client.ExclusiveAddressUse = false;
                _discovery.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _discovery.Client.Bind(new IPEndPoint(IPAddress.Any, WindowsLinkProtocol.DiscoveryPort));
                _identity = new(owner._directory, windowsPeer: true);
                Id = Convert.ToHexString(_identity.Fingerprint);
            }
            catch { listener?.Stop(); _discovery.Dispose(); _stop.Dispose(); throw; }
        }

        private static TcpListener StartListener()
        {
            for (int port = WindowsLinkProtocol.FirstSessionPort; port <= WindowsLinkProtocol.LastSessionPort; port++)
            {
                var listener = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
                try { listener.Start(ConnectionBudget); return listener; }
                catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                { listener.Stop(); }
                catch { listener.Stop(); throw; }
            }
            throw new SocketException((int)SocketError.AddressAlreadyInUse);
        }

        internal SrapIdentity Identity => _identity;
        internal int Port => _port;
        internal string Id { get; }
        internal CancellationToken Token { get; }
        internal WindowsLinkPairing? Pairing { get { lock (_gate) return _pairing; } }
        internal WindowsLinkPendingRelayOffer? RelayOffer { get { lock (_gate) return _relayOffer; } }
        internal WindowsLinkRelayHealth RelayHealth => _relayHealth;

        internal void Start()
        {
            NetworkChange.NetworkAddressChanged += NetworkChanged;
            _accept = AcceptAsync();
            _advertise = RespondAsync();
            _recover = RecoverAsync();
            if (_relayConfig is { } config)
            {
                _relayStop = CancellationTokenSource.CreateLinkedTokenSource(Token);
                _relay = MaintainRelayAsync(config, _relayStop.Token);
            }
            WakeDiscovery();
        }

        internal WindowsLinkPeer[] ConnectedPeers()
        {
            lock (_gate) return _peers.Values.Where(peer => peer.Ready).ToArray();
        }

        internal async Task UpdateRelayAsync(WindowsLinkRelayConfig? next)
        {
            CancellationTokenSource? previousStop = _relayStop;
            Task previousTask = _relay;
            _relayStop = null;
            _relay = Task.CompletedTask;
            if (previousStop != null)
            {
                try { previousStop.Cancel(); } catch (ObjectDisposedException) { }
            }
            try { await previousTask.ConfigureAwait(false); } catch { }
            previousStop?.Dispose();

            WindowsLinkPeer[] relayedPeers;
            lock (_gate)
            {
                relayedPeers = _peers.Values.Where(peer => peer.Relayed).ToArray();
                _relayConfig = next;
                foreach (var dial in _dials.Values) dial.RouteChanged?.TrySetResult();
            }
            foreach (var peer in relayedPeers) peer.Abort();

            _relayHealth = next == null ? WindowsLinkRelayHealth.Unconfigured : WindowsLinkRelayHealth.Idle;
            if (next != null && !_closing && !Token.IsCancellationRequested)
            {
                _relayStop = CancellationTokenSource.CreateLinkedTokenSource(Token);
                _relay = MaintainRelayAsync(next, _relayStop.Token);
                WakeDiscovery();
            }
            _owner.NotifyDevices();
        }

        internal void WakeRelay()
        {
            lock (_gate)
                if (!_closing && _relayWake.CurrentCount == 0)
                    try { _relayWake.Release(); } catch (ObjectDisposedException) { }
        }

        private void SetRelayHealth(WindowsLinkRelayConfig config, WindowsLinkRelayHealth health)
        {
            if (!ReferenceEquals(_relayConfig, config) || _relayHealth == health) return;
            _relayHealth = health;
            _owner.NotifyDevices();
        }

        internal bool PresentRelayOffer(WindowsLinkPeer peer, WindowsLinkPendingRelayOffer offer)
        {
            lock (_gate)
            {
                if (_closing || _peers.GetValueOrDefault(peer.Id) != peer || _relayOfferPeer != null)
                    return false;
                _relayOfferPeer = peer;
                _relayOffer = offer;
            }
            _owner.RelayOfferReceived?.Invoke();
            _owner.NotifyDevices();
            return true;
        }

        internal void ClearRelayOffer(WindowsLinkPeer peer, WindowsLinkPendingRelayOffer? expected = null)
        {
            lock (_gate)
            {
                if (_relayOfferPeer != peer || (expected != null && !ReferenceEquals(_relayOffer, expected))) return;
                _relayOfferPeer = null;
                _relayOffer = null;
            }
            _owner.NotifyDevices();
        }

        internal WindowsLinkPeer? Connected(string id) => Claimed(id) is { Ready: true } peer ? peer : null;
        internal WindowsLinkPeer? Claimed(string id) { lock (_gate) return _peers.GetValueOrDefault(id); }

        internal WindowsLinkCandidate[] Nearby()
        {
            lock (_gate)
                return _nearby.Values.Where(item => Fresh(item.Seen) && _owner.FindTrust(item.Device.Id) == null)
                    .Select(item => item.Device).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        private static bool Fresh(long seen) => Environment.TickCount64 - seen < 60_000;

        internal WindowsLinkCandidate? FindCandidate(string id)
        {
            lock (_gate) return _nearby.TryGetValue(id, out var entry) && Fresh(entry.Seen) ? entry.Device : null;
        }

        internal void WakeDiscovery()
        {
            lock (_gate)
                if (!_closing && _wake.CurrentCount == 0) _wake.Release();
        }

        private void NetworkChanged(object? sender, EventArgs args)
        {
            try
            {
                _subnets = ReadSubnets();
                lock (_gate) _nearby.Clear();
                WakeDiscovery();
            }
            catch (NetworkInformationException error) { ExceptionDiagnostics.Record("WindowsLink.NetworkChange", error); }
        }

        internal void AllowReconnect(string id) { lock (_gate) _remotePaused.Remove(id); }
        internal void PauseFromPeer(string id) { lock (_gate) _remotePaused.Add(id); }

        internal bool Claim(WindowsLinkPeer peer)
        {
            WindowsLinkPeer? replaced;
            lock (_gate)
            {
                if (_closing || ShouldYieldRelayToLan(peer)) return false;
                _peers.TryGetValue(peer.Id, out replaced);
                bool preferred = peer.Outgoing == (string.CompareOrdinal(Id, peer.Id) < 0);
                // Only replace a provisional connection. Direct LAN wins across transports;
                // the existing fingerprint/direction tie-breaker applies within one transport.
                if (replaced != null && (replaced.Ready || (replaced.Relayed != peer.Relayed
                    ? peer.Relayed : replaced.Outgoing == peer.Outgoing || !preferred))) return false;
                _peers[peer.Id] = peer;
                _remotePaused.Remove(peer.Id);
            }
            replaced?.Abort();
            return true;
        }

        internal void Ready(WindowsLinkPeer peer)
        {
            lock (_gate)
            {
                if (_closing || _peers.GetValueOrDefault(peer.Id) != peer || _owner.FindTrust(peer.Id) is not { Paused: false })
                    throw new IOException("Windows Link connection was superseded.");
                peer.Ready = true;
                _dials.GetValueOrDefault(peer.Id)?.RouteChanged?.TrySetResult();
            }
            _owner.NotifyDevices();
        }

        internal void Released(WindowsLinkPeer peer, bool reconnect)
        {
            bool changed;
            lock (_gate)
            {
                changed = _peers.GetValueOrDefault(peer.Id) == peer;
                if (changed) _peers.Remove(peer.Id);
            }
            ClearPairing(peer);
            ClearRelayOffer(peer);
            if (changed)
            {
                _owner.NotifyDevices();
                if (reconnect) WakeDiscovery();
            }
        }

        internal void Present(WindowsLinkPeer peer, WindowsLinkPairing pairing)
        {
            lock (_gate)
            {
                if (_closing || _peers.GetValueOrDefault(peer.Id) != peer ||
                    _pairingPeer != null && _pairingPeer.Id != peer.Id)
                    throw new IOException("A Windows Link pairing is already pending.");
                _pairingPeer = peer;
                _pairing = pairing;
            }
            if (!peer.Outgoing) _owner.PairingRequested?.Invoke();
            _owner.NotifyDevices();
        }

        internal void ClearPairing(WindowsLinkPeer peer)
        {
            lock (_gate)
            {
                if (_pairingPeer != peer) return;
                _pairingPeer = null;
                _pairing = null;
            }
            _owner.NotifyDevices();
        }

        internal Task DialAsync(string id, bool pair)
        {
            lock (_gate)
            {
                if (_closing) return Task.FromException(new IOException("Windows Link is off."));
                if (_peers.GetValueOrDefault(id) is { Ready: true }) return Task.CompletedTask;
                if (_dials.TryGetValue(id, out var pending)) return pending.Connected.Task;
                var candidate = FindCandidate(id);
                if (candidate == null && (pair || !CanRelay(id))) return Task.FromException(new IOException("The computer is unavailable."));
                var attempt = new DialAttempt();
                _dials.Add(id, attempt);
                if (!Track(() => DialCoreAsync(id, candidate, pair, attempt)))
                {
                    _dials.Remove(id);
                    attempt.Connected.TrySetException(new IOException("Too many Windows Link connections."));
                }
                return attempt.Connected.Task;
            }
        }

        private bool CanRelay(string peerId) =>
            RelayEnabled && !Token.IsCancellationRequested && _owner.FindTrust(peerId) is { Paused: false };

        internal Task<WindowsLinkRelayConnection> OpenRelayAsync(string peerId, bool outgoing, CancellationToken token,
            WindowsLinkRelayConfig? explicitConfig = null)
        {
            var config = explicitConfig ?? _relayConfig;
            if (config == null || !CanRelay(peerId)) throw new IOException("Windows Link relay is not available.");
            return WindowsLinkRelayTransport.ConnectAsync(config.Endpoint, config.Token, Id, peerId, outgoing, token, config.CertificateFingerprint);
        }

        // Call with _gate held. Recheck before claiming the peer, not after sending Ready to the remote.
        private bool ShouldYieldRelayToLan(WindowsLinkPeer peer) =>
            peer.Relayed && peer.Outgoing && _dials.TryGetValue(peer.Id, out var dial) && dial.CanTryLan(FindCandidate(peer.Id));

        private async Task DialCoreAsync(string id, WindowsLinkCandidate? initial, bool pair, DialAttempt attempt)
        {
            try
            {
                while (true)
                {
                    Token.ThrowIfCancellationRequested();
                    WindowsLinkCandidate? target;
                    TaskCompletionSource? routeChanged = null;
                    lock (_gate)
                    {
                        if (_closing || (!pair && _owner.FindTrust(id) is not { Paused: false }))
                            throw new IOException("Windows Link trust changed or the network is off.");
                        if (_peers.GetValueOrDefault(id) is { Ready: true })
                        {
                            attempt.Connected.TrySetResult();
                            return;
                        }

                        target = FindCandidate(id) ?? initial;
                        initial = null;
                        if (target != null && attempt.CanTryLan(target)) attempt.TriedLan.Add(target.Endpoint);
                        else
                        {
                            target = null;
                            if (pair) throw new IOException("Initial Windows Link pairing requires the local network.");
                            if (!CanRelay(id)) throw new IOException("Windows Link relay is not available.");
                            attempt.RouteChanged = routeChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        }
                    }

                    if (target != null)
                    {
                        if (await TryDialLanAsync(id, target, pair, attempt.Connected).ConfigureAwait(false)) return;
                        continue;
                    }

                    using var relay = await WaitForRelayAsync(id, attempt, routeChanged!).ConfigureAwait(false);
                    if (relay == null) continue; // a new LAN candidate or another ready session
                    if (!CanRelay(id)) throw new IOException("Windows Link trust changed.");

                    // Keep provisional relay failures separate from the caller's completion so a
                    // LAN candidate arriving after the outer match can still take over.
                    var relayReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var session = RunPeerAsync(relay.Client, id, false, relayReady, relay.Stream, relayOutgoing: true);
                    try
                    {
                        await Task.WhenAny(relayReady.Task, session).ConfigureAwait(false);
                        if (!relayReady.Task.IsCompleted) throw new IOException("Windows Link relay did not establish a control session.");
                        await relayReady.Task.ConfigureAwait(false);
                        attempt.Connected.TrySetResult();
                    }
                    catch (Exception error) when (IsTransportFailure(error) && ShouldRetryLan(id, attempt))
                    { continue; }
                    finally { await session.ConfigureAwait(false); }
                    return;
                }
            }
            catch (Exception error) { attempt.Connected.TrySetException(error); }
            finally { lock (_gate) _dials.Remove(id); }
        }

        private bool ShouldRetryLan(string id, DialAttempt attempt)
        {
            lock (_gate)
                return !_closing && (_peers.GetValueOrDefault(id) is { Ready: true } || attempt.CanTryLan(FindCandidate(id)));
        }

        private async Task<bool> TryDialLanAsync(string id, WindowsLinkCandidate target, bool pair, TaskCompletionSource connected)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    if (!IsLocal(target.Endpoint.Address)) throw new IOException("The computer left the local network.");
                    await client.ConnectAsync(target.Endpoint.Address, target.Endpoint.Port, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (!pair && CanRelay(id) && error is (IOException or SocketException or OperationCanceledException))
                { return false; }
            }
            // Never fall back on a direct TLS/authentication failure.
            await RunPeerAsync(client, id, pair, connected).ConfigureAwait(false);
            return true;
        }

        private async Task<WindowsLinkRelayConnection?> WaitForRelayAsync(string id, DialAttempt attempt, TaskCompletionSource routeChanged)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var config = _relayConfig;
            var opening = OpenRelayAsync(id, outgoing: true, stop.Token, config);
            bool takeRelay = false;
            try
            {
                while (true)
                {
                    await Task.WhenAny(opening, routeChanged.Task).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_peers.GetValueOrDefault(id) is { Ready: true } || attempt.CanTryLan(FindCandidate(id))
                            || !ReferenceEquals(_relayConfig, config))
                            return null;
                        if (opening.IsCompleted)
                        {
                            takeRelay = true;
                            break;
                        }
                        // The candidate may have disappeared before we could select it.
                        attempt.RouteChanged = routeChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }
                return await opening.ConfigureAwait(false);
            }
            catch (Exception error) when (IsTransportFailure(error) && ShouldRetryLan(id, attempt))
            { return null; }
            finally
            {
                lock (_gate) attempt.RouteChanged = null;
                if (!takeRelay)
                {
                    // Drain the loser before starting another dial; a match racing the wakeup
                    // still has an owner and must be closed even if cancellation loses.
                    try { await stop.CancelAsync().ConfigureAwait(false); }
                    finally
                    {
                        try { (await opening.ConfigureAwait(false)).Dispose(); }
                        catch (Exception error) when (IsTransportFailure(error)) { }
                    }
                }
            }
        }

        private static bool IsTransportFailure(Exception error) => error is IOException or SocketException or
            OperationCanceledException or System.Security.Authentication.AuthenticationException or ObjectDisposedException;

        // Every trusted and locally enabled peer gets one passive outbound rendezvous.
        // Renew it after each match, including while control is active: file lanes are independent.
        // Event-driven via _relayWake so idle CPU stays near zero.
        private async Task MaintainRelayAsync(WindowsLinkRelayConfig config, CancellationToken relayToken)
        {
            var listeners = new Dictionary<string, (CancellationTokenSource Stop, Task Work)>(StringComparer.Ordinal);
            try
            {
                while (!relayToken.IsCancellationRequested)
                {
                    var wanted = _owner._settings.Trusted.Where(t => !t.Paused).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
                    foreach (var id in listeners.Keys.Where(id => !wanted.Contains(id) || listeners[id].Work.IsCompleted).ToArray())
                    {
                        var item = listeners[id];
                        item.Stop.Cancel();
                        await item.Work.ConfigureAwait(false);
                        item.Stop.Dispose();
                        listeners.Remove(id);
                    }
                    foreach (var id in wanted)
                    {
                        if (!listeners.ContainsKey(id))
                        {
                            var stop = CancellationTokenSource.CreateLinkedTokenSource(relayToken);
                            var work = ListenRelayAsync(config, id, stop.Token);
                            listeners[id] = (stop, work);
                            _ = work.ContinueWith(_ => WakeRelay(), CancellationToken.None,
                                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        }
                    }
                    if (wanted.Count == 0) SetRelayHealth(config, WindowsLinkRelayHealth.Idle);
                    await _relayWake.WaitAsync(relayToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (relayToken.IsCancellationRequested) { }
            finally
            {
                foreach (var item in listeners.Values) item.Stop.Cancel();
                try { await Task.WhenAll(listeners.Values.Select(item => item.Work)).ConfigureAwait(false); }
                finally { foreach (var item in listeners.Values) item.Stop.Dispose(); }
            }
        }

        private async Task ListenRelayAsync(WindowsLinkRelayConfig config, string id, CancellationToken token)
        {
            int delay = 1;
            while (!token.IsCancellationRequested && CanRelay(id) && ReferenceEquals(_relayConfig, config))
            {
                WindowsLinkRelayConnection? relay = null;
                try
                {
                    relay = await OpenRelayAsync(id, outgoing: false, token, config).ConfigureAwait(false);
                    SetRelayHealth(config, WindowsLinkRelayHealth.Ready);
                    var matched = relay;
                    if (!token.IsCancellationRequested && CanRelay(id) && ReferenceEquals(_relayConfig, config) && Track(async () =>
                    {
                        using (matched)
                            await RunPeerAsync(matched.Client, id, false, null, matched.Stream, relayOutgoing: false).ConfigureAwait(false);
                    }, relayed: true))
                    {
                        relay = null; // tracked job owns the matched transport
                        delay = 1;
                        continue;
                    }
                }
                catch (WindowsLinkRelayLeaseExpiredException)
                {
                    // A valid lease elapsed normally. Renew promptly, but bound the rate
                    // even if a misconfigured relay returns expiry immediately.
                    SetRelayHealth(config, WindowsLinkRelayHealth.Ready);
                    delay = 1;
                    try { await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    continue;
                }
                catch (System.Security.Authentication.AuthenticationException)
                {
                    SetRelayHealth(config, WindowsLinkRelayHealth.CertificateError);
                }
                catch (WindowsLinkRelayAuthException)
                {
                    SetRelayHealth(config, WindowsLinkRelayHealth.AuthFailed);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    if (!token.IsCancellationRequested) SetRelayHealth(config, WindowsLinkRelayHealth.Unreachable);
                }
                finally { relay?.Dispose(); }
                try { await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                delay = Math.Min(delay * 2, 15);
            }
        }

        private bool Track(Func<Task> work, bool relayed = false)
        {
            lock (_gate)
            {
                var budget = relayed ? _relayConnections : _connections;
                if (_closing || budget.Count >= ConnectionBudget) return false;
                var task = Task.Run(work);
                budget.Add(task);
                _ = task.ContinueWith(completed =>
                {
                    if (completed.Exception is { } error) ExceptionDiagnostics.Record("WindowsLink.Connection", error);
                    lock (_gate) budget.Remove(completed);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return true;
            }
        }

        private async Task AcceptAsync()
        {
            while (!Token.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(Token).ConfigureAwait(false);
                    if (client.Client.RemoteEndPoint is not IPEndPoint endpoint || !IsLocal(endpoint.Address) ||
                        !Track(() => RunPeerAsync(client, null, false, null)))
                        client.Dispose();
                }
                catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    if (!Token.IsCancellationRequested) ExceptionDiagnostics.Record("WindowsLink.Accept", error);
                    return;
                }
            }
        }

        private async Task RunPeerAsync(TcpClient client, string? expected, bool pair, TaskCompletionSource? connected,
            Stream? relayStream = null, bool relayOutgoing = false)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    client.SendBufferSize = 16 * 1024;
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                    try
                    {
                        client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
                        client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
                        client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
                    }
                    catch (SocketException) { }
                    await using var peer = new WindowsLinkPeer(_owner, this, client, expected, relayStream, relayOutgoing);
                    await peer.RunAsync(pair, connected).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    if (connected?.TrySetException(error) != true && error is not (IOException or OperationCanceledException
                        or SocketException or System.Security.Authentication.AuthenticationException or ObjectDisposedException))
                        ExceptionDiagnostics.Record("WindowsLink.Peer", error);
                }
            }
        }

        private byte[] Advertisement(bool query) => WindowsLinkProtocol.Advertisement(query, _port, _identity.Fingerprint, _owner.Name);

        private async Task RespondAsync()
        {
            int receiveFailures = 0;
            try
            {
                while (!Token.IsCancellationRequested)
                {
                    UdpReceiveResult packet;
                    try { packet = await _discovery.ReceiveAsync(Token).ConfigureAwait(false); }
                    catch (SocketException error) when (!Token.IsCancellationRequested)
                    {
                        if (error.SocketErrorCode == SocketError.ConnectionReset) continue;
                        if (receiveFailures == 0) ExceptionDiagnostics.Record("WindowsLink.DiscoveryReceive", error);
                        receiveFailures = Math.Min(receiveFailures + 1, 4);
                        await Task.Delay(125 << receiveFailures, Token).ConfigureAwait(false);
                        continue;
                    }
                    receiveFailures = 0;
                    if (!Remember(packet, expectQuery: true)) continue;
                    try { await _discovery.SendAsync(Advertisement(false), packet.RemoteEndPoint, Token).ConfigureAwait(false); }
                    catch (SocketException error) when (!Token.IsCancellationRequested)
                    {
                        if (error.SocketErrorCode != SocketError.ConnectionReset)
                            ExceptionDiagnostics.Record("WindowsLink.DiscoveryReply", error);
                    }
                }
            }
            catch (Exception error) when (Token.IsCancellationRequested &&
                error is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        internal async Task FindAsync()
        {
            await _search.WaitAsync(Token).ConfigureAwait(false);
            try
            {
                using var request = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
                request.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(850));
                var data = Advertisement(true);
                foreach (var address in _subnets.Select(s => s.Broadcast).Distinct())
                    try { await request.SendAsync(data, new IPEndPoint(address, WindowsLinkProtocol.DiscoveryPort), timeout.Token).ConfigureAwait(false); }
                    catch (SocketException) { }
                while (true)
                {
                    var packet = await request.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    if (packet.RemoteEndPoint.Port == WindowsLinkProtocol.DiscoveryPort) Remember(packet, expectQuery: false);
                }
            }
            catch (OperationCanceledException) when (!Token.IsCancellationRequested) { }
            finally { _search.Release(); }
        }

        private bool Remember(UdpReceiveResult packet, bool expectQuery)
        {
            if (WindowsLinkProtocol.ReadAdvertisement(packet.Buffer) is not { } ad || ad.Query != expectQuery ||
                ad.Id == Id || !IsLocal(packet.RemoteEndPoint.Address)) return false;
            var candidate = new WindowsLinkCandidate(ad.Id, ad.Name, new IPEndPoint(packet.RemoteEndPoint.Address, ad.Port));
            bool changed;
            lock (_gate)
            {
                if (_closing) return false;
                if (_nearby.Count >= MaxNearby && !_nearby.ContainsKey(ad.Id))
                {
                    foreach (var expired in _nearby.Where(item => !Fresh(item.Value.Seen)).ToArray())
                        _nearby.Remove(expired.Key);
                    if (_nearby.Count >= MaxNearby && _owner.FindTrust(ad.Id) == null) return false;
                    if (_nearby.Count >= MaxNearby &&
                        _nearby.FirstOrDefault(item => _owner.FindTrust(item.Key) == null).Key is { } untrusted)
                        _nearby.Remove(untrusted);
                }
                changed = !_nearby.TryGetValue(ad.Id, out var before) || before.Device != candidate || !Fresh(before.Seen);
                _nearby[ad.Id] = (candidate, Environment.TickCount64);
                if (_dials.TryGetValue(ad.Id, out var dial) && dial.RouteChanged is { } change && dial.CanTryLan(candidate))
                    change.TrySetResult();
            }
            if (changed) _owner.NotifyDevices();
            MaybeDial(ad.Id);
            return true;
        }

        private bool NeedsConnection(WindowsLinkTrust trust, bool allowPending = false)
        {
            lock (_gate)
            {
                if (_closing || trust.Paused || _remotePaused.Contains(trust.Id)) return false;
                return allowPending ? _peers.GetValueOrDefault(trust.Id)?.Ready != true
                    : !_peers.ContainsKey(trust.Id) && !_dials.ContainsKey(trust.Id);
            }
        }

        private void MaybeDial(string id, bool preferOutgoing = true)
        {
            if (preferOutgoing && string.CompareOrdinal(Id, id) >= 0) return;
            if (_owner.FindTrust(id) is { } trust && NeedsConnection(trust) &&
                (FindCandidate(id) != null || CanRelay(id) && string.CompareOrdinal(Id, id) < 0))
                _ = ObserveDialAsync(DialAsync(id, pair: false));

            static async Task ObserveDialAsync(Task dial) { try { await dial.ConfigureAwait(false); } catch { } }
        }

        private async Task RecoverAsync()
        {
            int delay = 2;
            try
            {
                while (true)
                {
                    await _wake.WaitAsync(Token).ConfigureAwait(false);
                    do
                    {
                        try { await FindAsync().ConfigureAwait(false); }
                        catch (SocketException error) { ExceptionDiagnostics.Record("WindowsLink.Find", error); }
                        // Prefer one side during discovery. The other side also dials if only it saw the advertisement.
                        foreach (var trust in _owner._settings.Trusted)
                            MaybeDial(trust.Id, preferOutgoing: false);
                        if (!_owner._settings.Trusted.Any(trust => NeedsConnection(trust, allowPending: true))) break;
                        if (await _wake.WaitAsync(TimeSpan.FromSeconds(delay), Token).ConfigureAwait(false)) delay = 2;
                        else delay = Math.Min(delay * 2, 60);
                    } while (!Token.IsCancellationRequested);
                    delay = 2;
                }
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        }

        private bool IsLocal(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            uint ip = AddressBits(address);
            return _subnets.Any(subnet => (ip & subnet.Mask) == subnet.Network &&
                ip != subnet.Network && ip != AddressBits(subnet.Broadcast));
        }

        private sealed record Subnet(uint Network, uint Mask, IPAddress Broadcast);
        private static uint AddressBits(IPAddress address) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

        private static Subnet[] ReadSubnets()
        {
            var subnets = new List<Subnet>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var info in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.AddressFamily != AddressFamily.InterNetwork || info.PrefixLength is < 1 or > 30) continue;
                    uint ip = AddressBits(info.Address), mask = uint.MaxValue << (32 - info.PrefixLength);
                    byte[] bytes = new byte[4];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, ip | ~mask);
                    subnets.Add(new(ip & mask, mask, new IPAddress(bytes)));
                }
            }
            // Windows can report the loopback unicast address without a usable IPv4 prefix.
            if (!subnets.Any(subnet => subnet.Network == 0x7f000000))
                subnets.Add(new(0x7f000000, 0xff000000, IPAddress.Parse("127.255.255.255")));
            return subnets.ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            Task[] connections;
            lock (_gate)
            {
                _closing = true;
                connections = [.. _connections, .. _relayConnections];
            }
            NetworkChange.NetworkAddressChanged -= NetworkChanged;
            _stop.Cancel();
            _listener.Stop();
            _discovery.Dispose();
            try { await Task.WhenAll([_accept, _advertise, _recover, _relay, .. connections]).ConfigureAwait(false); }
            finally
            {
                // An explicit UI search may be unwinding after network cancellation.
                await _search.WaitAsync().ConfigureAwait(false);
                _search.Release();
                _identity.Dispose();
                _relayStop?.Dispose();
                _relayWake.Dispose();
                _stop.Dispose();
            }
        }
    }
}
