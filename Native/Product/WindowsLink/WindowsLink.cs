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
    internal bool Listening => _network != null;
    internal string Name => _settings.Name;
    internal WindowsLinkPairing? Pairing => _network?.Pairing;
    internal WindowsLinkCandidate[] Nearby => _network?.Nearby() ?? [];
    internal WindowsLinkDevice[] Devices => _settings.Trusted.Select(peer => new WindowsLinkDevice(peer.Id, peer.Name,
        _network?.Connected(peer.Id) != null, peer.Paused)).ToArray();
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
        DevicesChanged?.Invoke();
    }

    private void SetPaused(string id, bool paused)
    {
        Change(settings => settings with { Trusted = settings.Trusted.Select(peer => peer.Id == id ? peer with { Paused = paused } : peer).ToArray() });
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
        DevicesChanged?.Invoke();
    }

    internal void Revoked(string id)
    {
        Change(settings => settings with { Trusted = settings.Trusted.Where(peer => peer.Id != id).ToArray() });
        _network?.Claimed(id)?.StopFiles();
        Files.PeerClosed(id);
        DevicesChanged?.Invoke();
    }

    internal void SetFileReceiveFolder(string id, string path, WindowsLinkPeer? sender) =>
        Change(settings =>
        {
            var found = settings.Trusted.FirstOrDefault(peer => peer.Id == id)
                ?? throw new WindowsFileException(WindowsFileError.Disconnected);
            if (sender != null && (!settings.Enabled || found.Paused || !sender.SupportsFiles || Connected(id) != sender))
                throw new WindowsFileException(WindowsFileError.Disconnected);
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
            AtomicFile.WriteAllBytes(_path, JsonSerializer.SerializeToUtf8Bytes(next, WindowsLinkJson.Default.WindowsLinkSettings));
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
        private readonly SemaphoreSlim _search = new(1, 1);
        private readonly Dictionary<string, (WindowsLinkCandidate Device, long Seen)> _nearby = new(StringComparer.Ordinal);
        private readonly Dictionary<string, WindowsLinkPeer> _peers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Task> _dials = new(StringComparer.Ordinal);
        private readonly HashSet<string> _remotePaused = new(StringComparer.Ordinal);
        private readonly HashSet<Task> _connections = [];
        private volatile Subnet[] _subnets = ReadSubnets();
        private WindowsLinkPeer? _pairingPeer;
        private WindowsLinkPairing? _pairing;
        private int _port;
        private bool _closing;
        private Task _accept = Task.CompletedTask, _advertise = Task.CompletedTask, _recover = Task.CompletedTask;

        internal Network(WindowsLink owner)
        {
            _owner = owner;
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

        internal void Start()
        {
            NetworkChange.NetworkAddressChanged += NetworkChanged;
            _accept = AcceptAsync();
            _advertise = RespondAsync();
            _recover = RecoverAsync();
            WakeDiscovery();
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
                if (_closing) return false;
                _peers.TryGetValue(peer.Id, out replaced);
                bool preferred = peer.Outgoing == (string.CompareOrdinal(Id, peer.Id) < 0);
                if (replaced != null && (replaced.Ready || replaced.Outgoing == peer.Outgoing || !preferred)) return false;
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
                if (_dials.TryGetValue(id, out var pending)) return pending;
                if (FindCandidate(id) is not { } candidate) return Task.FromException(new IOException("The computer is unavailable."));
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _dials.Add(id, completion.Task);
                if (!Track(() => DialCoreAsync(candidate, pair, completion)))
                {
                    _dials.Remove(id);
                    completion.TrySetException(new IOException("Too many Windows Link connections."));
                }
                return completion.Task;
            }
        }

        private async Task DialCoreAsync(WindowsLinkCandidate target, bool pair, TaskCompletionSource connected)
        {
            try
            {
                using var client = new TcpClient(AddressFamily.InterNetwork);
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    if (!IsLocal(target.Endpoint.Address)) throw new IOException("The computer left the local network.");
                    await client.ConnectAsync(target.Endpoint.Address, target.Endpoint.Port, deadline.Token).ConfigureAwait(false);
                }
                await RunPeerAsync(client, target.Id, pair, connected).ConfigureAwait(false);
            }
            catch (Exception error) { connected.TrySetException(error); }
            finally { lock (_gate) _dials.Remove(target.Id); }
        }

        private bool Track(Func<Task> work)
        {
            lock (_gate)
            {
                if (_closing || _connections.Count >= ConnectionBudget) return false;
                var task = Task.Run(work);
                _connections.Add(task);
                _ = task.ContinueWith(completed =>
                {
                    if (completed.Exception is { } error) ExceptionDiagnostics.Record("WindowsLink.Connection", error);
                    lock (_gate) _connections.Remove(completed);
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

        private async Task RunPeerAsync(TcpClient client, string? expected, bool pair, TaskCompletionSource? connected)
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
                    await using var peer = new WindowsLinkPeer(_owner, this, client, expected);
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
            if (_owner.FindTrust(id) is { } trust && NeedsConnection(trust) && FindCandidate(id) != null)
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
                connections = _connections.ToArray();
            }
            NetworkChange.NetworkAddressChanged -= NetworkChanged;
            _stop.Cancel();
            _listener.Stop();
            _discovery.Dispose();
            try { await Task.WhenAll([_accept, _advertise, _recover, .. connections]).ConfigureAwait(false); }
            finally
            {
                // An explicit UI search may be unwinding after network cancellation.
                await _search.WaitAsync().ConfigureAwait(false);
                _search.Release();
                _identity.Dispose();
                _stop.Dispose();
            }
        }
    }
}
