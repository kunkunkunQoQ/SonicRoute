using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed class WindowsLinkException(WindowsLinkResult result) : IOException(result.ToString())
{
    internal WindowsLinkResult Result { get; } = result;
}

internal sealed class WindowsLinkPlaybackException(Exception cause) : IOException("Windows Link playback could not start.", cause);

internal sealed partial class WindowsLinkPeer : IAsyncDisposable
{
    private const int MaxJobs = 80;
    private readonly WindowsLink _owner;
    private readonly WindowsLink.Network _network;
    private readonly TcpClient _client;
    private readonly string? _expected;
    private readonly bool _relayed;
    private readonly SslStream _tls;
    private readonly WindowsLinkReader _reader = new();
    private readonly CancellationTokenSource _stop, _writeTimeout;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly object _gate = new();
    private readonly HashSet<Task> _jobs = [];
    private readonly TaskCompletionSource _established = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<Guid, WindowsLinkReceive> _receiving = [];
    private readonly Dictionary<Guid, (Guid App, WindowsLinkSend Send)> _sending = [];
    private readonly Dictionary<Guid, NativeAppIconService.IconBitmap?> _iconCache = [];
    private readonly HashSet<Guid> _requestedIcons = [];
    private readonly Dictionary<Guid, int> _iconRetries = [];
    private readonly HashSet<Guid> _pendingIcons = [];
    private readonly Dictionary<Guid, TaskCompletionSource<WindowsLinkRelayOfferResult>> _outgoingRelayOffers = [];
    private IDisposable? _watch;
    private Channel<WindowsLinkApp[]>? _publishing;
    private WindowsLinkApp[] _sentApps = [], _apps = [];
    private Guid _watching, _publishingId;
    private bool _disposing, _loadingIcons, _advertisedCapture, _catalogSelected;
    private volatile bool _ready;
    internal bool Ready { get => _ready; set => _ready = value; }
    internal bool RemoteSupportsRelaySync { get; private set; }
    internal Task Established => _established.Task;
    internal string Id { get; private set; } = "";
    internal string Name { get; private set; } = "";
    internal bool Outgoing { get; }
    internal bool Relayed => _relayed;
    internal CancellationToken Token { get; }
    internal WindowsLinkApp[] Apps => Volatile.Read(ref _apps);
    internal event Action? CatalogChanged;

    internal WindowsLinkPeer(WindowsLink owner, WindowsLink.Network network, TcpClient client, string? expected,
        Stream? relayStream = null, bool relayOutgoing = false)
    {
        _owner = owner;
        _network = network;
        _client = client;
        _expected = expected;
        _relayed = relayStream != null;
        Outgoing = _relayed ? relayOutgoing : expected != null;
        if (_relayed && expected == null) throw new ArgumentException("Relayed connections require a pinned peer.");
        _stop = CancellationTokenSource.CreateLinkedTokenSource(network.Token);
        Token = _stop.Token;
        _writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _tls = new(relayStream ?? client.GetStream(), leaveInnerStreamOpen: false, (_, cert, _, _) =>
        {
            string? id = WindowsLinkProtocol.CertificateId(cert);
            if (id == null || id == network.Id || (expected != null && expected != id)) return false;
            Id = id;
            return true;
        });
    }

    internal async Task RunAsync(bool requestPairing, TaskCompletionSource? connected)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(Token);
        handshake.CancelAfter(TimeSpan.FromSeconds(6));
        var certificate = _network.Identity.Certificate;
        if (Outgoing)
            await _tls.AuthenticateAsClientAsync(ClientAuthentication(certificate), handshake.Token).ConfigureAwait(false);
        else
            await _tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate, ClientCertificateRequired = true,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck, EnabledSslProtocols = TlsVersions,
                ApplicationProtocols = [WindowsFileLane.Protocol]
            }, handshake.Token).ConfigureAwait(false);
        if (Id.Length == 0 || !_tls.IsMutuallyAuthenticated || !_tls.IsEncrypted)
            throw new AuthenticationException("A Windows Link peer certificate is required.");

        if (_relayed && (Id != _expected || _owner.FindTrust(Id) is not { Paused: false }))
            throw new AuthenticationException("Remote Windows Link requires an existing, enabled pairing.");
        if (_tls.NegotiatedApplicationProtocol == WindowsFileLane.Protocol)
        {
            _client.SendBufferSize = WindowsFileLane.ChunkSize;
            await _owner.Files.ServeAsync(Id, _tls, Token).ConfigureAwait(false);
            return;
        }

        var known = _owner.FindTrust(Id);
        if (known?.Paused == true) throw new IOException("Windows Link was disconnected manually.");
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        try
        {
            _advertisedCapture = WindowsLinkCatalog.CanAttemptCapture || WindowsLinkCatalog.CanAttemptSystemCapture;
            // PCM support belongs to the wire protocol. A receive request checks the actual local renderer.
            var hello = new WindowsLinkHello(WindowsLinkProtocol.Version,
                WindowsLinkProtocol.PcmCapability
                    | (_advertisedCapture ? WindowsLinkProtocol.CaptureCapability : 0)
                    | WindowsLinkProtocol.RelaySyncCapability,
                _owner.Name, known != null, requestPairing, SrapClient.NearbyCommitment(_network.Identity.Fingerprint, nonce),
                WindowsFileLane.Version, _network.Port, FileSession, ExtendedFiles: true);
            await SendAsync(WindowsLinkMessage.Hello, Guid.Empty,
                JsonSerializer.SerializeToUtf8Bytes(hello, WindowsLinkJson.Default.WindowsLinkHello), handshake.Token).ConfigureAwait(false);
            var remote = JsonSerializer.Deserialize((await ExpectAsync(WindowsLinkMessage.Hello, handshake.Token).ConfigureAwait(false)).Span,
                WindowsLinkJson.Default.WindowsLinkHello);
            if (remote == null || Outgoing && remote.Pair)
                throw new InvalidDataException("Invalid Windows Link hello.");
            Name = WindowsLinkProtocol.Name(remote.Name);
            RemoteSupportsRelaySync = (remote.Capabilities & WindowsLinkProtocol.RelaySyncCapability) != 0;
            if (remote.FilePort is > 0 and <= ushort.MaxValue &&
                remote.FileSession != Guid.Empty)
            {
                _remoteFileSession = remote.FileSession;
                _remoteFilePort = remote.FilePort;
                RemoteExtendedFiles = remote.ExtendedFiles;
            }
            bool pairing = known == null || !remote.Trusted;
            if (_relayed && (pairing || remote.Pair || requestPairing))
                throw new AuthenticationException("Remote Windows Link cannot establish or replace trust.");
            if (pairing && !requestPairing && !remote.Pair)
            {
                if (known != null && !remote.Trusted) _owner.Revoked(Id);
                throw new AuthenticationException("Both computers must be paired.");
            }
            if (pairing && remote.Commitment is not { Length: 32 })
                throw new InvalidDataException("Invalid Windows Link pairing commitment.");
            if (!_network.Claim(this)) throw new WindowsLinkException(WindowsLinkResult.Busy);
            if (pairing)
            {
                await SendAsync(WindowsLinkMessage.Reveal, Guid.Empty, nonce, handshake.Token).ConfigureAwait(false);
                var peerNonce = (await ExpectAsync(WindowsLinkMessage.Reveal, handshake.Token).ConfigureAwait(false)).ToArray();
                var commitment = SrapClient.NearbyCommitment(Convert.FromHexString(Id), peerNonce);
                if (!CryptographicOperations.FixedTimeEquals(commitment, remote.Commitment))
                    throw new AuthenticationException("Windows Link pairing changed.");
                string code = Outgoing ? WindowsLinkProtocol.PairingCode(_network.Id, Id, nonce, peerNonce) :
                    WindowsLinkProtocol.PairingCode(Id, _network.Id, peerNonce, nonce);
                handshake.CancelAfter(TimeSpan.FromSeconds(90));
                await ConfirmAsync(code, handshake.Token).ConfigureAwait(false);
                handshake.CancelAfter(TimeSpan.FromSeconds(5));
            }
            Token.ThrowIfCancellationRequested();
            _owner.SavePeer(Id, Name, pairing);
            await SendAsync(WindowsLinkMessage.Ready, Guid.Empty, default, handshake.Token).ConfigureAwait(false);
            await ExpectAsync(WindowsLinkMessage.Ready, handshake.Token).ConfigureAwait(false);
            _network.Ready(this);
            _established.TrySetResult();
            connected?.TrySetResult();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
            _network.ClearPairing(this);
        }
        // File lanes have independent relay connections but share this control session's
        // lifetime. Keep the encrypted control lane active even during file-only transfers.
        Task heartbeat = _relayed ? RelayHeartbeatAsync() : Task.CompletedTask;
        try
        {
            while (!Token.IsCancellationRequested)
            {
                var (type, id, payload) = await _reader.ReadAsync(_tls, Token).ConfigureAwait(false);
                if (_owner.FindTrust(Id) is not { Paused: false }) return;
                Dispatch(type, id, payload);
            }
        }
        finally
        {
            Abort();
            await heartbeat.ConfigureAwait(false);
        }
    }

    private async Task RelayHeartbeatAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(Token).ConfigureAwait(false))
                await SendAsync(WindowsLinkMessage.Heartbeat, Guid.Empty, default, Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch { Abort(); } // a failed control write cannot leave file operations attached to a dead session
    }

    private async Task ConfirmAsync(string code, CancellationToken token)
    {
        using var interaction = CancellationTokenSource.CreateLinkedTokenSource(token);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _network.Present(this, new WindowsLinkPairing(Name, code, decision, Abort));
        async Task<bool> RemoteAsync()
        {
            var payload = await ExpectAsync(WindowsLinkMessage.Approve, interaction.Token).ConfigureAwait(false);
            if (payload.Span[0] > 1) throw new InvalidDataException("Invalid Windows Link approval.");
            return payload.Span[0] == 1;
        }
        var remote = RemoteAsync();
        try
        {
            var local = decision.Task.WaitAsync(interaction.Token);
            if (await Task.WhenAny(local, remote).ConfigureAwait(false) == remote && !await remote.ConfigureAwait(false))
                throw new OperationCanceledException("Pairing declined.");
            bool approved = await local.ConfigureAwait(false);
            await SendAsync(WindowsLinkMessage.Approve, Guid.Empty, new byte[] { approved ? (byte)1 : (byte)0 }, interaction.Token)
                .ConfigureAwait(false);
            if (!approved || !await remote.ConfigureAwait(false)) throw new OperationCanceledException("Pairing declined.");
        }
        finally
        {
            interaction.Cancel();
            try { await remote.ConfigureAwait(false); } catch { }
        }
    }

    private async ValueTask<ReadOnlyMemory<byte>> ExpectAsync(WindowsLinkMessage expected, CancellationToken token)
    {
        while (true)
        {
            var (kind, _, data) = await _reader.ReadAsync(_tls, token).ConfigureAwait(false);
            if (kind > WindowsLinkMessage.FileSettings) continue;
            return kind == expected ? data : throw new InvalidDataException("Unexpected Windows Link handshake frame.");
        }
    }

    internal async ValueTask SendAsync(WindowsLinkMessage kind, Guid id, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (!await _write.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false))
        {
            Abort();
            throw new TimeoutException("Windows Link could not write a frame.");
        }
        try
        {
            token.ThrowIfCancellationRequested();
            // A canceled frame may have been partly written. Only the session can cancel an in-flight write.
            _writeTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            try { await WindowsLinkProtocol.WriteAsync(_tls, kind, id, data, _writeTimeout.Token).ConfigureAwait(false); }
            catch { Abort(); throw; }
        }
        finally
        {
            _writeTimeout.CancelAfter(Timeout.Infinite);
            _write.Release();
        }
    }

    private Task Queue(Func<Task> work)
    {
        lock (_gate)
        {
            if (_disposing) return Task.FromCanceled(new CancellationToken(canceled: true));
            if (_jobs.Count >= MaxJobs) throw new IOException("Too many Windows Link requests.");
            var job = Task.Run(work);
            _jobs.Add(job);
            _ = job.ContinueWith(complete =>
            {
                lock (_gate) _jobs.Remove(complete);
                if (complete.Exception is { InnerException: not WindowsLinkException } error && !Token.IsCancellationRequested)
                    ExceptionDiagnostics.Record("WindowsLink.Operation", error);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return job;
        }
    }

    private void Dispatch(WindowsLinkMessage type, Guid id, ReadOnlyMemory<byte> payload)
    {
        switch (type)
        {
            case WindowsLinkMessage.Disconnect:
                _network.PauseFromPeer(Id);
                Abort();
                break;
            case WindowsLinkMessage.Revoke:
                _owner.Revoked(Id);
                Abort();
                break;
            case WindowsLinkMessage.FileCancel:
                CancelFile(id);
                break;
            case WindowsLinkMessage.FileSettings when SupportsFiles:
                FileSettingsChanged?.Invoke();
                break;
            case WindowsLinkMessage.Watch:
                Watch(id, payload.Span[0]);
                break;
            case WindowsLinkMessage.Catalog:
                ReceiveCatalog(id, payload.Span);
                break;
            case WindowsLinkMessage.GetIcon:
                RequestLocalIcon(id);
                break;
            case WindowsLinkMessage.Icon:
                ReceiveIcon(id, payload.Span);
                break;
            case WindowsLinkMessage.Start:
                ReceiveStart(id, payload.Span);
                break;
            case WindowsLinkMessage.Result:
                lock (_gate)
                    if (_receiving.TryGetValue(id, out var pending))
                        pending.Started.TrySetResult(payload.Span[0] <= (byte)WindowsLinkResult.Failed
                            ? (WindowsLinkResult)payload.Span[0] : WindowsLinkResult.Unavailable);
                break;
            case WindowsLinkMessage.Stop:
                lock (_gate)
                {
                    if (_sending.TryGetValue(id, out var sending)) sending.Send.Cancel();
                    if (_receiving.TryGetValue(id, out var receiving)) _ = StopReceivingAsync(receiving, notify: false);
                }
                break;
            case WindowsLinkMessage.Pcm:
                WindowsLinkReceive? source;
                lock (_gate) _receiving.TryGetValue(id, out source);
                if (source?.Started.Task.IsCompletedSuccessfully == true && source.Started.Task.Result == WindowsLinkResult.Ok)
                    source.Write(payload.Span);
                break;
            case WindowsLinkMessage.FileSettings:
            case WindowsLinkMessage.Heartbeat:
                break;
            case WindowsLinkMessage.RelayOffer:
                ReceiveRelayOffer(id, payload.ToArray());
                break;
            case WindowsLinkMessage.RelayOfferReply:
                ReceiveRelayOfferReply(id, payload.Span);
                break;
            default:
                if (type > WindowsLinkMessage.FileSettings) break;
                throw new InvalidDataException("Unexpected Windows Link message.");
        }
    }

    internal async Task<WindowsLinkRelayOfferResult> SendRelayOfferAsync(WindowsLinkRelayOffer offer, CancellationToken cancellationToken)
    {
        if (!Ready || !RemoteSupportsRelaySync) throw new NotSupportedException("The remote computer does not support relay sync.");
        Guid offerId = Guid.NewGuid();
        var pending = new TaskCompletionSource<WindowsLinkRelayOfferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposing || !Ready) throw new IOException("Windows Link peer disconnected.");
            _outgoingRelayOffers.Add(offerId, pending);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token, cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(65));
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(offer, WindowsLinkJson.Default.WindowsLinkRelayOffer);
        try
        {
            await SendAsync(WindowsLinkMessage.RelayOffer, offerId, payload, deadline.Token).ConfigureAwait(false);
            return await pending.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
            lock (_gate) _outgoingRelayOffers.Remove(offerId);
        }
    }

    private void ReceiveRelayOffer(Guid id, byte[] payload)
    {
        WindowsLinkRelayOffer? offer = null;
        try
        {
            offer = JsonSerializer.Deserialize(payload, WindowsLinkJson.Default.WindowsLinkRelayOffer);
        }
        catch (JsonException) { }
        finally { CryptographicOperations.ZeroMemory(payload); }

        if (offer == null || _owner.FindTrust(Id) is not { Paused: false }
            || !WindowsLinkRelayTransport.TryNormalizeEndpoint(offer.Endpoint, out string endpoint)
            || !WindowsLinkRelayTransport.IsValidToken(offer.Token?.Trim())
            || !WindowsLinkRelayTransport.TryNormalizeFingerprint(offer.CertificateFingerprint, out string? fp))
        {
            Queue(() => SendRelayOfferReplyAsync(id, WindowsLinkRelayOfferResult.Declined));
            return;
        }
        var normalized = new WindowsLinkRelayOffer(endpoint, offer.Token!.Trim(), fp);
        Queue(async () =>
        {
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var pending = new WindowsLinkPendingRelayOffer(Id, Name, normalized, decision, () => decision.TrySetResult(false));
            if (!_network.PresentRelayOffer(this, pending))
            {
                await SendRelayOfferReplyAsync(id, WindowsLinkRelayOfferResult.Busy).ConfigureAwait(false);
                return;
            }
            var reply = WindowsLinkRelayOfferResult.Declined;
            try
            {
                bool approved = await decision.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (approved)
                {
                    await _owner.SetRelayAsync(normalized.Endpoint, normalized.Token, normalized.CertificateFingerprint).ConfigureAwait(false);
                    reply = WindowsLinkRelayOfferResult.Accepted;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                ExceptionDiagnostics.Record("WindowsLink.RelayOffer", error);
            }
            finally
            {
                _network.ClearRelayOffer(this, pending);
            }
            if (!Token.IsCancellationRequested)
                await SendRelayOfferReplyAsync(id, reply).ConfigureAwait(false);
        });
    }

    private void ReceiveRelayOfferReply(Guid id, ReadOnlySpan<byte> payload)
    {
        var result = payload[0] <= (byte)WindowsLinkRelayOfferResult.Busy
            ? (WindowsLinkRelayOfferResult)payload[0] : WindowsLinkRelayOfferResult.Declined;
        TaskCompletionSource<WindowsLinkRelayOfferResult>? pending;
        lock (_gate) _outgoingRelayOffers.TryGetValue(id, out pending);
        pending?.TrySetResult(result);
    }

    private async Task SendRelayOfferReplyAsync(Guid id, WindowsLinkRelayOfferResult result)
    {
        try { await SendAsync(WindowsLinkMessage.RelayOfferReply, id, new byte[] { (byte)result }, Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or TimeoutException) { }
    }

    internal void SelectCatalog(bool visible)
    {
        lock (_gate)
        {
            _catalogSelected = visible;
            UpdateCatalogWatch();
        }
    }

    private void UpdateCatalogWatch()
    {
        // Active streams still use the catalog for the source app's display name and icon.
        bool needed = _catalogSelected || _receiving.Count != 0;
        if (_disposing || (_watching != Guid.Empty) == needed) return;
        Guid id = needed ? Guid.NewGuid() : _watching;
        _watching = needed ? id : Guid.Empty;
        _requestedIcons.Clear();
        _iconRetries.Clear();
        foreach (Guid empty in _iconCache.Where(entry => entry.Value == null).Select(entry => entry.Key).ToArray())
            _iconCache.Remove(empty);
        _ = SendWatchAsync(id, needed);
    }

    private async Task SendWatchAsync(Guid id, bool visible)
    {
        try { await SendAsync(WindowsLinkMessage.Watch, id, new byte[] { visible ? (byte)1 : (byte)0 }, Token).ConfigureAwait(false); }
        catch { Abort(); }
    }

    private void Watch(Guid id, byte value)
    {
        if (value > 1) throw new InvalidDataException("Invalid Windows Link catalog subscription.");
        if (value == 0 && _publishingId != id) return;
        if (value == 1 && _publishingId == id) return;
        _watch?.Dispose();
        _watch = null;
        _publishing?.Writer.TryComplete();
        lock (_gate)
        {
            _publishingId = value == 1 ? id : Guid.Empty;
            _pendingIcons.Clear();
        }
        if (value == 0) return;
        var pending = Channel.CreateBounded<WindowsLinkApp[]>(new BoundedChannelOptions(1)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        _publishing = pending;
        _watch = _owner.Catalog.Subscribe(apps => pending.Writer.TryWrite(apps));
        Queue(async () =>
        {
            WindowsLinkApp[]? previous = null;
            await foreach (var snapshot in pending.Reader.ReadAllAsync(Token).ConfigureAwait(false))
            {
                var apps = !_advertisedCapture && snapshot.Any(app => app.CanCapture)
                    ? snapshot.Select(app => app with { CanCapture = false }).ToArray() : snapshot;
                if (previous != null && previous.SequenceEqual(apps)) continue;
                lock (_gate)
                {
                    if (_publishingId != id) return;
                    _sentApps = apps;
                }
                var data = JsonSerializer.SerializeToUtf8Bytes(apps, WindowsLinkJson.Default.WindowsLinkAppArray);
                await SendAsync(WindowsLinkMessage.Catalog, id, data, Token).ConfigureAwait(false);
                previous = apps;
            }
        });
    }

    private void ReceiveCatalog(Guid id, ReadOnlySpan<byte> data)
    {
        lock (_gate) if (_watching != id) return;
        var apps = JsonSerializer.Deserialize(data, WindowsLinkJson.Default.WindowsLinkAppArray);
        if (apps == null || apps.Length > WindowsLinkProtocol.MaxApps || apps.Any(app =>
            app == null || app.Instance == Guid.Empty || !SrapInvite.IsFingerprint(app.Application) ||
            app.Name is not { Length: > 0 and <= 96 } || WindowsLinkProtocol.Label(app.Name) != app.Name) ||
            apps.Select(app => app.Instance).Distinct().Count() != apps.Length)
            throw new InvalidDataException("Invalid Windows Link application catalog.");
        List<Guid>? updatedIcons = null;
        lock (_gate)
        {
            if (_watching != id) return;
            Volatile.Write(ref _apps, apps);
            foreach (var source in _receiving.Values)
            {
                var current = source.App;
                var update = apps.FirstOrDefault(app => app.Instance == current.Instance &&
                    string.Equals(app.Application, current.Application, StringComparison.OrdinalIgnoreCase));
                if (update != null && source.UpdateApp(update))
                    (updatedIcons ??= []).Add(update.Icon);
            }
            var active = apps.Select(app => app.Icon).Concat(_receiving.Values.Select(source => source.App.Icon)).ToHashSet();
            _requestedIcons.RemoveWhere(key => !active.Contains(key));
            foreach (var old in _iconRetries.Keys.Where(key => !active.Contains(key)).ToArray()) _iconRetries.Remove(old);
            foreach (var old in _iconCache.Keys.Where(key => !active.Contains(key)).ToArray()) _iconCache.Remove(old);
        }
        if (updatedIcons != null)
        {
            foreach (Guid icon in updatedIcons) GetIcon(icon);
            _owner.NotifySources();
        }
        CatalogChanged?.Invoke();
    }

    internal NativeAppIconService.IconBitmap? GetCachedIcon(Guid id)
    {
        lock (_gate) return _iconCache.GetValueOrDefault(id);
    }

    internal NativeAppIconService.IconBitmap? GetIcon(Guid id)
    {
        if (id == Guid.Empty) return null;
        lock (_gate)
        {
            if (_iconCache.TryGetValue(id, out var cached)) return cached;
            if (_watching == Guid.Empty || !_apps.Any(app => app.Icon == id) || !_requestedIcons.Add(id)) return null;
        }
        Queue(async () =>
        {
            try { await SendAsync(WindowsLinkMessage.GetIcon, id, default, Token).ConfigureAwait(false); }
            catch { lock (_gate) _requestedIcons.Remove(id); }
        });
        return null;
    }

    private void RequestLocalIcon(Guid id)
    {
        lock (_gate)
        {
            if (!_sentApps.Any(app => app.Icon == id) || !_pendingIcons.Add(id)) return;
            if (_loadingIcons) return;
            _loadingIcons = true;
            Queue(async () =>
            {
                while (true)
                {
                    Guid next;
                    lock (_gate)
                    {
                        if (_pendingIcons.Count == 0) { _loadingIcons = false; return; }
                        next = _pendingIcons.First();
                        _pendingIcons.Remove(next);
                    }
                    var data = await _owner.Catalog.IconAsync(next, Token).ConfigureAwait(false);
                    await SendAsync(WindowsLinkMessage.Icon, next, data, Token).ConfigureAwait(false);
                }
            });
        }
    }

    private void ReceiveIcon(Guid id, ReadOnlySpan<byte> data)
    {
        NativeAppIconService.IconBitmap? icon = null;
        if (data.Length != 0)
        {
            if (data.Length < 2 || data[0] is 0 or > 64 || data[1] is 0 or > 64 ||
                data.Length != 2 + data[0] * data[1] * 4)
                throw new InvalidDataException("Invalid Windows Link icon.");
            icon = new(data[2..].ToArray(), data[0], data[1]);
        }
        bool updateSource;
        lock (_gate)
        {
            if (!_requestedIcons.Contains(id)) return;
            int retries = _iconRetries.GetValueOrDefault(id);
            if (icon == null && _watching != Guid.Empty && retries < 2)
            {
                _iconRetries[id] = retries + 1;
                _ = RetryIconAsync(id, _watching, retries + 1);
                return;
            }
            _requestedIcons.Remove(id);
            _iconRetries.Remove(id);
            _iconCache[id] = icon;
            updateSource = _receiving.Values.Any(source => source.IsActive && source.App.Icon == id);
        }
        CatalogChanged?.Invoke();
        if (updateSource) _owner.NotifySources();
    }

    private async Task RetryIconAsync(Guid id, Guid watch, int retry)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(retry == 1 ? 2 : 4), Token).ConfigureAwait(false);
            lock (_gate)
                if (_watching != watch || !_requestedIcons.Contains(id) || _iconRetries.GetValueOrDefault(id) != retry) return;
            await SendAsync(WindowsLinkMessage.GetIcon, id, default, Token).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
                if (_watching == watch && _iconRetries.GetValueOrDefault(id) == retry)
                {
                    _requestedIcons.Remove(id);
                    _iconRetries.Remove(id);
                }
        }
    }

    internal Task StartReceivingAsync(WindowsLinkApp app, bool shared)
    {
        if (!shared && !app.DeviceAudio) throw new WindowsLinkException(WindowsLinkResult.ExclusiveUnavailable);
        lock (_gate)
        {
            var current = Apps.FirstOrDefault(item => item.Instance == app.Instance && item.CanCapture);
            if (_disposing || Token.IsCancellationRequested || !Ready || current == null)
                throw new WindowsLinkException(WindowsLinkResult.Unavailable);
            var replaced = new List<WindowsLinkReceive>();
            foreach (var existing in _receiving.Values)
            {
                if (existing.App.Instance == current.Instance && existing.Shared == shared && !existing.Token.IsCancellationRequested)
                    return existing.StartTask;
                if (current.DeviceAudio) { replaced.Add(existing); continue; }
                if (existing.App.DeviceAudio && !existing.Token.IsCancellationRequested)
                    throw new WindowsLinkException(WindowsLinkResult.Busy);
                if (string.Equals(existing.App.Application, current.Application, StringComparison.OrdinalIgnoreCase))
                    throw new WindowsLinkException(WindowsLinkResult.Busy);
            }
            if (_receiving.Count - replaced.Count >= WindowsLinkProtocol.MaxStreams || _jobs.Count >= MaxJobs)
                throw new WindowsLinkException(WindowsLinkResult.Busy);
            var source = new WindowsLinkReceive(this, current, shared, _owner.AudioPreferences, _owner.NotifySources);
            _receiving.Add(source.Stream, source);
            UpdateCatalogWatch();
            return source.StartTask = Queue(async () =>
            {
                foreach (var previous in replaced) await StopReceivingCoreAsync(previous, notify: true).ConfigureAwait(false);
                await StartReceivingCoreAsync(source).ConfigureAwait(false);
            });
        }
    }

    private async Task StartReceivingCoreAsync(WindowsLinkReceive source)
    {
        bool requested = false;
        try
        {
            lock (_gate)
            {
                source.Token.ThrowIfCancellationRequested();
                if (!_receiving.ContainsKey(source.Stream) || !_owner.ReserveSource(source))
                    throw new WindowsLinkException(WindowsLinkResult.Busy);
            }
            try
            {
                await PrepareSavedPhoneOutputsAsync(source).ConfigureAwait(false);
                await source.Playback.StartConfirmedAsync(source.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new WindowsLinkPlaybackException(error);
            }
            if (!source.App.DeviceAudio) GetIcon(source.App.Icon);
            var request = new byte[17];
            source.App.Instance.TryWriteBytes(request);
            request[16] = source.Shared ? (byte)1 : (byte)0;
            requested = true;
            await SendAsync(WindowsLinkMessage.Start, source.Stream, request, source.Token).ConfigureAwait(false);
            var result = await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(6), source.Token).ConfigureAwait(false);
            if (result != WindowsLinkResult.Ok) throw new WindowsLinkException(result);
            await source.FirstPacket.Task.WaitAsync(TimeSpan.FromSeconds(4), source.Token).ConfigureAwait(false);
            lock (_gate)
            {
                source.Token.ThrowIfCancellationRequested();
                if (!_receiving.ContainsKey(source.Stream)) throw new WindowsLinkException(WindowsLinkResult.Unavailable);
                source.Playback.RememberPlayback();
                source.Visible = true;
            }
            _owner.NotifySources();
        }
        catch
        {
            await StopReceivingCoreAsync(source, requested).ConfigureAwait(false);
            throw;
        }
    }

    private async Task PrepareSavedPhoneOutputsAsync(WindowsLinkReceive source)
    {
        var missing = _owner.AudioPreferences?.FindExternalAudio(source.PreferenceKey)?.Outputs
            .OfType<string>().Where(id => AndroidOutputIdentity.IsPhoneOutput(id)
                && PcRoutingApi.ResolvePersistentOutputId(id) == null).ToArray();
        if (missing is not { Length: > 0 }) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try { await PcRoutingApi.PrepareSavedPhoneOutputsAsync(missing, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!source.Token.IsCancellationRequested && deadline.IsCancellationRequested) { }
        catch (Exception error) when (error is not OperationCanceledException)
        { ExceptionDiagnostics.Record("WindowsLink.Playback.RestorePhoneOutput", error); }
    }

    private void ReceiveStart(Guid id, ReadOnlySpan<byte> data)
    {
        Guid app = new(data[..16]);
        if (app == Guid.Empty || data[16] > 1) throw new InvalidDataException("Invalid Windows Link capture request.");
        bool system = app == WindowsLinkCatalog.SystemAudioId;
        bool shared = data[16] != 0;
        WindowsLinkResult result;
        lock (_gate)
        {
            if (_sending.ContainsKey(id) || _receiving.ContainsKey(id))
                throw new InvalidDataException("Duplicate Windows Link stream ID.");
            if (!shared && !system) result = WindowsLinkResult.ExclusiveUnavailable;
            else if (!(system ? WindowsLinkCatalog.CanAttemptSystemCapture : WindowsLinkCatalog.CanAttemptCapture) ||
                !_sentApps.Any(candidate => candidate.Instance == app && candidate.CanCapture))
                result = WindowsLinkResult.Unavailable;
            else if (_sending.Count >= WindowsLinkProtocol.MaxStreams ||
                _sending.Values.Any(existing => !existing.Send.Token.IsCancellationRequested &&
                    (existing.App == app || system || existing.App == WindowsLinkCatalog.SystemAudioId)))
                result = WindowsLinkResult.Busy;
            else
            {
                var sender = new WindowsLinkSend(Token, observeSignal: system && !shared);
                _sending.Add(id, (app, sender));
                Queue(() => StreamAsync(id, app, system, shared, sender));
                return;
            }
        }
        Queue(() => SendResultAsync(id, result));
    }

    private Task SendResultAsync(Guid id, WindowsLinkResult result) =>
        SendAsync(WindowsLinkMessage.Result, id, new byte[] { (byte)result }, Token).AsTask();

    private async Task StreamAsync(Guid id, Guid app, bool system, bool shared, WindowsLinkSend sender)
    {
        WindowsLinkCatalog.Entry? target = null;
        Task? capture = null;
        IPcProcessSilenceLease? silence = null;
        IDisposable? reservation = null;
        CancellationTokenRegistration monitor = default;
        bool started = false;
        try
        {
            reservation = _owner.ReserveCapture(system && !shared) ?? throw new WindowsLinkException(WindowsLinkResult.Busy);
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(sender.Token);
            setup.CancelAfter(TimeSpan.FromSeconds(4));
            if (system)
            {
                capture = Task.Factory.StartNew(() => ProcessCapture.Run((uint)Environment.ProcessId,
                    new Guid(ProcessCaptureIdentity.SessionId), sender.Token, sender.Write, started: null, excludeProcessTree: true),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                if (await Task.WhenAny(sender.FirstPacket, capture).WaitAsync(setup.Token).ConfigureAwait(false) == capture)
                {
                    await capture.ConfigureAwait(false);
                    throw new WindowsLinkException(WindowsLinkResult.Unavailable);
                }
                if (!shared)
                {
                    bool hadSignal = sender.HasSignal;
                    silence = PhoneMirrorIsolation.AcquireSystemPlayback() ??
                        throw new WindowsLinkException(WindowsLinkResult.ExclusiveUnavailable);
                    monitor = silence.Invalidated.UnsafeRegister(static state => ((WindowsLinkSend)state!).Cancel(), sender);
                    if (hadSignal)
                    {
                        try { await sender.NextSignal().WaitAsync(TimeSpan.FromSeconds(1), setup.Token).ConfigureAwait(false); }
                        catch (TimeoutException) { throw new WindowsLinkException(WindowsLinkResult.ExclusiveUnavailable); }
                    }
                }
            }
            else
            {
                target = _owner.Catalog.CaptureTarget(app);
                if (target == null) throw new WindowsLinkException(WindowsLinkResult.Unavailable);
                await LocalAppOutputMirrors.AttachWindowsAsync(target, sender, setup.Token).ConfigureAwait(false);
                await sender.FirstPacket.WaitAsync(setup.Token).ConfigureAwait(false);
            }
            sender.Token.ThrowIfCancellationRequested();
            await SendResultAsync(id, WindowsLinkResult.Ok).ConfigureAwait(false);
            started = true;
            var pump = sender.PumpAsync(this, id);
            if (capture != null && await Task.WhenAny(pump, capture).ConfigureAwait(false) == capture)
            {
                sender.Cancel();
                try { await pump.ConfigureAwait(false); }
                catch (OperationCanceledException) when (sender.Token.IsCancellationRequested) { }
                await capture.ConfigureAwait(false);
            }
            else await pump.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (sender.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!Token.IsCancellationRequested)
            {
                ExceptionDiagnostics.Record("WindowsLink.Capture", error);
                if (!started)
                    await SendResultAsync(id, error is WindowsLinkException link ? link.Result :
                        error is PlatformNotSupportedException or COMException or TimeoutException or OperationCanceledException
                            ? WindowsLinkResult.Unavailable : WindowsLinkResult.Failed).ConfigureAwait(false);
            }
        }
        finally
        {
            sender.Cancel();
            monitor.Dispose();
            lock (_gate) _sending.Remove(id);
            try
            {
                if (target != null) await LocalAppOutputMirrors.DetachWindowsAsync(target.Pid, sender).ConfigureAwait(false);
                if (capture != null) await capture.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                try { silence?.Dispose(); }
                finally { reservation?.Dispose(); sender.Dispose(); }
                if (started && !Token.IsCancellationRequested)
                    await SendAsync(WindowsLinkMessage.Stop, id, default, Token).ConfigureAwait(false);
            }
        }
    }

    internal Task StopReceivingAsync(WindowsLinkReceive source, bool notify) =>
        Queue(() => StopReceivingCoreAsync(source, notify));

    private async Task StopReceivingCoreAsync(WindowsLinkReceive source, bool notify)
    {
        bool wasVisible;
        lock (_gate)
        {
            if (!_receiving.Remove(source.Stream)) return;
            source.Cancel();
            wasVisible = source.Visible;
            source.Visible = false;
            UpdateCatalogWatch();
        }
        if (wasVisible) _owner.NotifySources();
        await RetireSourceAsync(source, notify).ConfigureAwait(false);
    }

    private async Task RetireSourceAsync(WindowsLinkReceive source, bool notify)
    {
        var playback = source.DisposeAsync();
        try
        {
            if (notify && !Token.IsCancellationRequested)
                await SendAsync(WindowsLinkMessage.Stop, source.Stream, default, Token).ConfigureAwait(false);
        }
        catch { Abort(); }
        finally
        {
            try { await playback.ConfigureAwait(false); }
            finally { _owner.ReleaseSource(source); }
        }
    }

    internal async Task CloseAsync(WindowsLinkMessage reason)
    {
        try { if (Ready) await SendAsync(reason, Guid.Empty, default, Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or TimeoutException) { }
        finally { Abort(); }
        await _finished.Task.ConfigureAwait(false);
    }

    internal void Abort()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _client.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            Task[] pending;
            WindowsLinkReceive[] sources;
            TaskCompletionSource<WindowsLinkRelayOfferResult>[] offers;
            bool reconnect;
            lock (_gate)
            {
                _disposing = true;
                reconnect = Ready;
                Ready = false;
                pending = _jobs.ToArray();
                sources = _receiving.Values.ToArray();
                _receiving.Clear();
                offers = _outgoingRelayOffers.Values.ToArray();
                _outgoingRelayOffers.Clear();
            }
            Abort();
            _established.TrySetCanceled(Token);
            foreach (var offer in offers) offer.TrySetCanceled(Token);
            _watch?.Dispose();
            _publishing?.Writer.TryComplete();
            _network.Released(this, reconnect);
            if (sources.Any(source => source.Visible)) _owner.NotifySources();
            await Task.WhenAll(sources.Select(source => RetireSourceAsync(source, notify: false))).ConfigureAwait(false);
            try { await Task.WhenAll(pending).ConfigureAwait(false); } catch { }
        }
        finally
        {
            await _write.WaitAsync().ConfigureAwait(false);
            try { await _tls.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                _writeTimeout.Dispose();
                _write.Release();
                _network.Released(this, reconnect: false);
                _stop.Dispose();
                _finished.TrySetResult();
            }
        }
    }
}
