using System.Buffers.Binary;
using System.Net.Sockets;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using CertificateRequest = Org.BouncyCastle.Tls.CertificateRequest;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SonicRoute.AndroidAudio;

/// <summary>TLS 1.3 and Android pairing authentication for the direct ADB transport.</summary>
internal static class AdbPairingTls
{
    // AOSP tls_connection.cpp exports sizeof(kExportedKeyLabel), including the NUL.
    // Schannel strips the terminator. The pairing channel must support a binary label.
    private const string KeyingMaterialLabel = "adb-label\0";
    private const int KeyingMaterialSize = 64;

    public static async Task<string> PairAsync(
        string host,
        int port,
        string pairingPassword,
        AdbKeyStore keyStore,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pairingPassword))
            throw new ArgumentException("Pairing password cannot be empty.", nameof(pairingPassword));

        var ip = System.Net.IPAddress.Parse(host);
        for (int attempt = 0; ; attempt++)
        {
            using var tcp = new TcpClient(ip.AddressFamily);
            using var reg = cancellationToken.Register(static s => ((TcpClient)s!).Dispose(), tcp);
            try { await tcp.ConnectAsync(ip, port, cancellationToken).ConfigureAwait(false); }
            catch (SocketException ex) when (attempt == 0 && ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                // A just-advertised listener may still be starting. No pairing bytes have been sent.
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is SocketException or IOException or ObjectDisposedException)
            {
                throw AndroidError.WithCode(new IOException("Unable to start pairing client.", ex), AndroidErrorCode.PairClientStartFailed);
            }
            return await ExchangeAsync(tcp, host, port, pairingPassword, keyStore, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<string> ExchangeAsync(TcpClient tcp, string host, int port, string pairingPassword,
        AdbKeyStore keyStore, CancellationToken cancellationToken)
    {
        tcp.NoDelay = true;

        var clientCert = keyStore.GetTlsClientCertificate();
        Channel channel;
        try
        {
            channel = await OpenClientAsync(tcp.GetStream(), clientCert, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is IOException or SocketException or ObjectDisposedException)
        {
            throw AndroidError.WithPairHandshakeClosed(
                AndroidError.WithCode(new IOException("Unable to start pairing client.", ex), AndroidErrorCode.PairClientStartFailed));
        }

        using (channel)
        {
            Stream tls = channel.Stream;

            byte[] outKey;
            try
            {
                var spake = channel.StartHandshake(isClient: true, pairingPassword);
                await WritePacketAsync(tls, Spake25519.PacketTypeSpake2Msg, spake.MyMessage, cancellationToken).ConfigureAwait(false);

                var (msgType, peerSpakeMsg) = await ReadPacketAsync(tls, maxPayloadBytes: 256, cancellationToken).ConfigureAwait(false);
                if (msgType != Spake25519.PacketTypeSpake2Msg)
                    throw new InvalidDataException($"Unexpected pairing packet type {msgType}; expected SPAKE2_MSG.");

                outKey = spake.ProcessPeerMessage(peerSpakeMsg);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is IOException or SocketException or CryptographicException or ObjectDisposedException)
            {
                throw AndroidError.WithCode(new IOException("Unable to start pairing client.", ex), AndroidErrorCode.PairClientStartFailed);
            }

            string guid;
            try
            {
                using var cipher = new Spake25519.PairingAesCipher(outKey);

                byte[] myPeerInfo = Spake25519.EncodePeerInfo(Spake25519.PeerInfoRsaPubKey, keyStore.GetPublicKeyLine());
                byte[] encryptedMyInfo = cipher.Encrypt(myPeerInfo);
                await WritePacketAsync(tls, Spake25519.PacketTypePeerInfo, encryptedMyInfo, cancellationToken).ConfigureAwait(false);

                var (infoType, encryptedPeerInfo) = await ReadPacketAsync(tls, maxPayloadBytes: 16384, cancellationToken).ConfigureAwait(false);
                if (infoType != Spake25519.PacketTypePeerInfo)
                    throw new InvalidDataException($"Unexpected pairing packet type {infoType}; expected PEER_INFO.");

                byte[] peerPlain = cipher.Decrypt(encryptedPeerInfo);
                var peer = Spake25519.DecodePeerInfo(peerPlain);
                if (peer.Type != Spake25519.PeerInfoDeviceGuid)
                    throw new InvalidDataException("Unexpected pairing peer type.");
                guid = peer.Value;
            }
            catch (AuthenticationTagMismatchException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw AndroidError.WithCode(new IOException("Wrong password.", ex), AndroidErrorCode.PairWrongPassword);
            }

            cancellationToken.ThrowIfCancellationRequested();
            string endpoint = host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[')
                ? $"[{host}]:{port}"
                : $"{host}:{port}";
            return string.IsNullOrWhiteSpace(guid)
                ? $"Successfully paired to {endpoint}"
                : $"Successfully paired to {endpoint} [guid={guid}]";
        }
    }

    internal static async Task<string> AcceptPairingServerAsync(
        Stream rawStream,
        X509Certificate2 serverCert,
        string expectedPairingPassword,
        string serverGuid,
        CancellationToken cancellationToken)
    {
        using var abort = cancellationToken.Register(static state => ((Stream)state!).Dispose(), rawStream);
        var server = new PairingServer(serverCert);
        var protocol = new TlsServerProtocol(rawStream);
        await Task.Run(() => protocol.Accept(server), cancellationToken).ConfigureAwait(false);
        using var channel = new Channel(protocol, server.Exporter);
        Stream tls = channel.Stream;
        var spake = channel.StartHandshake(isClient: false, expectedPairingPassword);
        await WritePacketAsync(tls, Spake25519.PacketTypeSpake2Msg, spake.MyMessage, cancellationToken).ConfigureAwait(false);

        var (msgType, peerSpakeMsg) = await ReadPacketAsync(tls, maxPayloadBytes: 256, cancellationToken).ConfigureAwait(false);
        if (msgType != Spake25519.PacketTypeSpake2Msg)
            throw new IOException($"Unexpected pairing packet type {msgType}; expected SPAKE2_MSG.");

        byte[] outKey = spake.ProcessPeerMessage(peerSpakeMsg);
        using var cipher = new Spake25519.PairingAesCipher(outKey);

        byte[] myPeerInfo = Spake25519.EncodePeerInfo(Spake25519.PeerInfoDeviceGuid, serverGuid);
        byte[] encryptedMyInfo = cipher.Encrypt(myPeerInfo);
        await WritePacketAsync(tls, Spake25519.PacketTypePeerInfo, encryptedMyInfo, cancellationToken).ConfigureAwait(false);

        var (infoType, encryptedPeerInfo) = await ReadPacketAsync(tls, maxPayloadBytes: 16384, cancellationToken).ConfigureAwait(false);
        if (infoType != Spake25519.PacketTypePeerInfo)
            throw new IOException($"Unexpected pairing packet type {infoType}; expected PEER_INFO.");

        byte[] peerPlain = cipher.Decrypt(encryptedPeerInfo);
        var (_, clientPubKey) = Spake25519.DecodePeerInfo(peerPlain);
        return clientPubKey;
    }

    private static async Task WritePacketAsync(Stream stream, byte type, byte[] payload, CancellationToken token)
    {
        byte[] header = new byte[6];
        header[0] = Spake25519.PairingPacketVersion;
        header[1] = type;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(2, 4), (uint)payload.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task<(byte Type, byte[] Payload)> ReadPacketAsync(Stream stream, int maxPayloadBytes, CancellationToken token)
    {
        byte[] header = new byte[6];
        await ReadExactAsync(stream, header, token).ConfigureAwait(false);
        if (header[0] != Spake25519.PairingPacketVersion)
            throw new InvalidDataException($"Unsupported pairing packet version {header[0]}.");
        byte type = header[1];
        uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(2, 4));
        if (length == 0 || length > (uint)maxPayloadBytes)
            throw new InvalidDataException($"Invalid pairing packet length {length}.");
        byte[] payload = new byte[length];
        await ReadExactAsync(stream, payload, token).ConfigureAwait(false);
        return (type, payload);
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset), token).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException("Pairing stream closed prematurely.");
            offset += n;
        }
    }

    internal static async Task<Channel> OpenClientAsync(Stream stream, X509Certificate2? cert, CancellationToken token)
    {
        var protocol = new TlsClientProtocol(stream);
        var client = new PairingClient(cert);
        // The caller owns the socket and closes it on cancellation, including during blocking TLS I/O.
        await Task.Run(() => protocol.Connect(client), token).ConfigureAwait(false);
        return new Channel(protocol, client.Exporter);
    }

    internal sealed class Channel(TlsProtocol protocol, byte[] exporter) : IDisposable
    {
        internal Stream Stream => protocol.Stream;
        internal ReadOnlySpan<byte> Binding => exporter;

        internal Spake25519.HandshakeSession StartHandshake(bool isClient, string password)
        {
            int size = Encoding.UTF8.GetByteCount(password);
            var data = new byte[size + exporter.Length];
            try
            {
                Encoding.UTF8.GetBytes(password, data);
                exporter.CopyTo(data, size);
                return new Spake25519.HandshakeSession(isClient, data);
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(exporter);
            try { protocol.Close(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { }
        }
    }

    private sealed class PairingClient(X509Certificate2? certificate) : DefaultTlsClient(new BcTlsCrypto()), TlsAuthentication
    {
        internal byte[] Exporter { get; private set; } = [];
        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv13.Only();
        public override TlsAuthentication GetAuthentication() => this;
        public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
        {
            // The new phone is authenticated by the code and TLS binding, not a public CA.
            if (serverCertificate.Certificate.IsEmpty) throw new TlsFatalAlert(AlertDescription.bad_certificate);
        }

        public TlsCredentials? GetClientCredentials(CertificateRequest request)
        {
            if (certificate == null) return null;
            if (!request.SupportedSignatureAlgorithms.Contains(SignatureAndHashAlgorithm.rsa_pss_rsae_sha256))
                throw new TlsFatalAlert(AlertDescription.handshake_failure);
            return new CertificateSigner(Crypto, certificate, request.GetCertificateRequestContext());
        }

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            Exporter = m_context.ExportKeyingMaterial(KeyingMaterialLabel, null, KeyingMaterialSize);
        }
    }

    // The test peer requests a client certificate just like the Android pairing service.
    private sealed class PairingServer(X509Certificate2 certificate) : DefaultTlsServer(new BcTlsCrypto())
    {
        internal byte[] Exporter { get; private set; } = [];
        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv13.Only();
        public override TlsCredentials GetCredentials() => new CertificateSigner(Crypto, certificate, []);
        public override CertificateRequest GetCertificateRequest() =>
            new([], [SignatureAndHashAlgorithm.rsa_pss_rsae_sha256], null, null);
        public override void NotifyClientCertificate(Certificate certificate)
        {
            if (certificate.IsEmpty) throw new TlsFatalAlert(AlertDescription.bad_certificate);
        }

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            Exporter = m_context.ExportKeyingMaterial(KeyingMaterialLabel, null, KeyingMaterialSize);
        }
    }

    // Use the existing ADB key through Windows. No export of the private key into the TLS library.
    private sealed class CertificateSigner(TlsCrypto crypto, X509Certificate2 certificate, byte[] context)
        : TlsCredentialedSigner, TlsStreamSigner
    {
        private readonly MemoryStream transcript = new();
        public Certificate Certificate { get; } = new(context, [new CertificateEntry(crypto.CreateCertificate(certificate.RawData), null)]);
        public SignatureAndHashAlgorithm SignatureAndHashAlgorithm => SignatureAndHashAlgorithm.rsa_pss_rsae_sha256;
        public TlsStreamSigner GetStreamSigner() => this;
        public Stream Stream => transcript;
        public byte[] GetSignature() => GenerateRawSignature(SHA256.HashData(transcript.ToArray()));
        public byte[] GenerateRawSignature(byte[] hash)
        {
            using var rsa = certificate.GetRSAPrivateKey() ?? throw new CryptographicException("No ADB client key.");
            return rsa.SignHash(hash, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }
    }
}
