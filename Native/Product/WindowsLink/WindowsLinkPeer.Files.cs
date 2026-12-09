using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class WindowsLinkPeer
{
    private const SslProtocols TlsVersions = SslProtocols.Tls12 | SslProtocols.Tls13;
    private Guid _remoteFileSession;
    private int _remoteFilePort;
    private long _fileSequence, _highestFileSequence;
    private volatile bool _fileClosing;
    private HashSet<long>? _seenFileRequests;
    private Dictionary<Guid, CancellationTokenSource>? _fileOperations;
    internal Guid FileSession { get; } = Guid.NewGuid();
    internal bool RemoteExtendedFiles { get; private set; }
    internal bool SupportsFiles => Ready && !_fileClosing && _remoteFilePort != 0 && !Token.IsCancellationRequested;
    internal event Action? FileSettingsChanged;
    internal IPEndPoint? FileEndpoint => !_relayed && SupportsFiles && _client.Client?.RemoteEndPoint is IPEndPoint endpoint
        ? new IPEndPoint(endpoint.Address, _remoteFilePort) : null;

    private static SslClientAuthenticationOptions ClientAuthentication(X509Certificate2 certificate, bool files = false) => new()
    {
        TargetHost = "SonicRoute Windows Link",
        ClientCertificates = new X509CertificateCollection { certificate },
        LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        EnabledSslProtocols = TlsVersions,
        ApplicationProtocols = files ? [WindowsFileLane.Protocol] : null
    };

    internal async Task<FileClient> OpenFileAsync(WindowsFileOperation operation, string? folder, WindowsFileEntry[]? entries,
        CancellationToken token)
    {
        var endpoint = FileEndpoint;
        if (_owner.Connected(Id) != this || _owner.FindTrust(Id) is not { Paused: false } || !SupportsFiles || (!_relayed && endpoint == null))
            throw new WindowsFileException(WindowsFileError.Disconnected);
        var request = new WindowsFileRequest(_remoteFileSession, Interlocked.Increment(ref _fileSequence), operation, folder, entries);
        Guid id = Guid.NewGuid();
        CancellationTokenSource active;
        lock (_gate)
        {
            if (_disposing || !SupportsFiles) throw new WindowsFileException(WindowsFileError.Disconnected);
            active = TrackFile(id, token);
        }

        TcpClient? socket = null;
        WindowsLinkRelayConnection? relay = null;
        var activeToken = active.Token;
        SslStream? tls = null;
        string stage = "Connect";
        try
        {
            if (_relayed)
            {
                relay = await _network.OpenRelayAsync(Id, outgoing: true, active.Token).ConfigureAwait(false);
                socket = relay.Client;
            }
            else socket = new TcpClient(AddressFamily.InterNetwork);
            socket.NoDelay = true;
            socket.SendBufferSize = WindowsFileLane.ChunkSize;
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(6));
            if (relay == null) await socket.ConnectAsync(endpoint!, handshake.Token).ConfigureAwait(false);
            stage = "Authenticate";
            tls = new SslStream((Stream?)relay?.Stream ?? socket.GetStream(), leaveInnerStreamOpen: false, (_, certificate, _, _) =>
                WindowsLinkProtocol.CertificateId(certificate) == Id);
            await tls.AuthenticateAsClientAsync(ClientAuthentication(_network.Identity.Certificate, files: true), handshake.Token).ConfigureAwait(false);
            if (!tls.IsMutuallyAuthenticated || !tls.IsEncrypted || _owner.Connected(Id) != this)
                throw new WindowsFileException(WindowsFileError.Disconnected);
            if (tls.NegotiatedApplicationProtocol != WindowsFileLane.Protocol)
                throw new WindowsFileException(WindowsFileError.Unsupported);
            stage = "Request";
            var client = new FileClient(this, socket, tls, active, id, relay);
            try
            {
                await client.Lane.WriteJsonAsync(WindowsLinkMessage.FileRequest, request, WindowsFileJson.Default.WindowsFileRequest,
                    handshake.Token).ConfigureAwait(false);
                return client;
            }
            catch { client.Dispose(); throw; }
        }
        catch (Exception error)
        {
            Exception failure = error is OperationCanceledException && !activeToken.IsCancellationRequested
                ? new TimeoutException("Windows Link file " + stage + " timed out.", error) : error;
            if (!token.IsCancellationRequested && !Token.IsCancellationRequested)
                WindowsFileDiagnostics.Record(stage + "." + operation, failure, folder, id);
            socket?.Dispose();
            tls?.Dispose();
            relay?.Dispose();
            ReleaseFile(id, active);
            active.Dispose();
            if (!ReferenceEquals(error, failure)) throw failure;
            throw;
        }
    }

    internal bool TryBindFile(Guid id, WindowsFileRequest request, CancellationToken transport, out CancellationTokenSource operation)
    {
        operation = null!;
        lock (_gate)
        {
            if (_disposing || !Ready || _fileClosing || Token.IsCancellationRequested || _owner.FindTrust(Id) is not { Paused: false } ||
                request.Session != FileSession || request.Sequence <= 0 ||
                request.Sequence <= _highestFileSequence - 64 || _fileOperations?.ContainsKey(id) == true)
                return false;
            var seen = _seenFileRequests ??= [];
            if (!seen.Add(request.Sequence)) return false;
            if (request.Sequence > _highestFileSequence)
            {
                _highestFileSequence = request.Sequence;
                seen.RemoveWhere(sequence => sequence <= _highestFileSequence - 64);
            }
            operation = TrackFile(id, transport);
            return true;
        }
    }

    private CancellationTokenSource TrackFile(Guid id, CancellationToken token)
    {
        var operation = CancellationTokenSource.CreateLinkedTokenSource(Token, token);
        (_fileOperations ??= []).Add(id, operation);
        return operation;
    }

    internal void ReleaseFile(Guid id, CancellationTokenSource operation)
    {
        lock (_gate)
            if (_fileOperations?.GetValueOrDefault(id) == operation) _fileOperations.Remove(id);
    }

    private void CancelFile(Guid id)
    {
        CancellationTokenSource? operation;
        lock (_gate) operation = _fileOperations?.GetValueOrDefault(id);
        CancelFile(operation);
    }

    internal void StopFiles()
    {
        CancellationTokenSource[] pending;
        lock (_gate)
        {
            if (_fileClosing) return;
            _fileClosing = true;
            pending = _fileOperations?.Values.ToArray() ?? [];
        }
        foreach (var operation in pending) CancelFile(operation);
    }

    private static void CancelFile(CancellationTokenSource? operation)
    {
        try { operation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal async Task SendFileCancellationAsync(Guid id)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(750));
        try { await SendAsync(WindowsLinkMessage.FileCancel, id, default, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException) { }
    }

    internal void NotifyFileSettings()
    {
        if (!SupportsFiles) return;
        _ = Queue(async () =>
        {
            try { await SendAsync(WindowsLinkMessage.FileSettings, Guid.NewGuid(), default, Token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException) { }
        });
    }

    internal sealed class FileClient(WindowsLinkPeer peer, TcpClient socket, SslStream stream,
        CancellationTokenSource operation, Guid id, WindowsLinkRelayConnection? relay = null) : IDisposable
    {
        internal WindowsFileLane Lane { get; } = new(stream, operation.Token, id);
        internal CancellationToken Token => operation.Token;

        public void Dispose()
        {
            peer.ReleaseFile(id, operation);
            socket.Dispose();
            stream.Dispose();
            relay?.Dispose();
            Lane.Dispose();
            operation.Dispose();
        }
    }
}
