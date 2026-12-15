using System.Buffers;
using System.Buffers.Binary;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal enum WindowsLinkMessage : byte
{
    Hello = 1, Reveal, Approve, Ready, Disconnect, Revoke, Watch, Catalog, GetIcon, Icon,
    Start, Result, Stop, Pcm,
    FileRequest, FileInfo, FilePage, FilePlan, FileItem, FileChunk, FileDigest, FileSaved, FileAck, FileDone, FileError,
    FileCancel, FileSettings, Heartbeat,
    RelayOffer, RelayOfferReply
}

internal enum WindowsLinkRelayOfferResult : byte { Declined, Accepted, Busy }
internal sealed record WindowsLinkRelayOffer(string Endpoint, string Token, string? CertificateFingerprint = null)
{
    public override string ToString() => $"WindowsLinkRelayOffer(Endpoint={Endpoint}, Pinned={CertificateFingerprint != null})";
}
internal sealed record WindowsLinkPendingRelayOffer(string PeerId, string PeerName, WindowsLinkRelayOffer Offer,
    TaskCompletionSource<bool> Decision, Action Cancel);

internal enum WindowsLinkResult : byte { Ok, Unavailable, ExclusiveUnavailable, Busy, Failed }
internal sealed record WindowsLinkHello(int Version, int Capabilities, string Name, bool Trusted, bool Pair, byte[] Commitment,
    int FileVersion = 0, int FilePort = 0, Guid FileSession = default, bool ExtendedFiles = false);
internal sealed record WindowsLinkTrust(string Id, string Name, bool Paused = false,
    string? ReceiveFolder = null);
internal sealed record WindowsLinkSettings(bool Enabled, string Name, WindowsLinkTrust[] Trusted,
    string? RelayEndpoint = null, string? RelayToken = null, string? RelayCertFingerprint = null)
{
    // Records otherwise include every positional property when formatted for diagnostics.
    public override string ToString() => $"WindowsLinkSettings(Enabled={Enabled}, Paired={Trusted?.Length ?? 0}, RelayConfigured={RelayToken != null}, RelayPinned={RelayCertFingerprint != null})";
}
internal sealed record WindowsLinkApp(Guid Instance, string Application, string Name, bool CanCapture, Guid Icon, bool DeviceAudio = false);
internal enum WindowsLinkRoute { None, Lan, Relay }
internal sealed record WindowsLinkDevice(string Id, string Name, WindowsLinkRoute Route, bool Paused)
{
    internal bool Connected => Route != WindowsLinkRoute.None;
}
internal sealed record WindowsLinkCandidate(string Id, string Name, System.Net.IPEndPoint Endpoint);
internal sealed record WindowsLinkPairing(string Name, string Code, TaskCompletionSource<bool> Decision, Action Cancel);

[JsonSerializable(typeof(WindowsLinkHello))]
[JsonSerializable(typeof(WindowsLinkSettings))]
[JsonSerializable(typeof(WindowsLinkRelayOffer))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(WindowsLinkApp[]))]
internal sealed partial class WindowsLinkJson : JsonSerializerContext;

internal static class WindowsLinkProtocol
{
    internal const int Version = 1, PcmCapability = 1, CaptureCapability = 2, RelaySyncCapability = 4;
    internal const int HeaderSize = 21, MaxApps = 64, MaxPeers = 16, MaxStreams = 4;
    internal const int MaxPcm = 4096, MaxIcon = 64 * 64 * 4 + 2, MaxCatalog = 96 * 1024;
    internal const int DiscoveryPort = 41075;
    // Keep the bounded listener range in sync with the Full Store firewall manifest.
    internal const int FirstSessionPort = 41076, LastSessionPort = 41091;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string Name(string? name)
    {
        string value = name?.Trim() ?? "";
        if (value.Length is < 1 or > 64 || value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new ArgumentException("Invalid device name.");
        _ = Utf8.GetByteCount(value);
        return value;
    }

    internal static string Label(string value)
    {
        string label = new(value.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) !=
            System.Globalization.UnicodeCategory.Format).Take(96).ToArray());
        if (label.Length != 0 && char.IsHighSurrogate(label[^1])) label = label[..^1];
        return label.Trim();
    }

    internal static string? CertificateId(X509Certificate? certificate)
    {
        if (certificate == null) return null;
        using var cert = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var now = DateTime.UtcNow;
        if (now < cert.NotBefore.ToUniversalTime() || now > cert.NotAfter.ToUniversalTime()) return null;
        using var key = cert.GetECDsaPublicKey();
        return key?.KeySize == 256 ? Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())) : null;
    }

    internal static string PairingCode(string client, string server, byte[] clientNonce, byte[] serverNonce)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("SonicRoute Windows Link/1 pairing\0"u8);
        hash.AppendData(Convert.FromHexString(client));
        hash.AppendData(Convert.FromHexString(server));
        hash.AppendData(clientNonce);
        hash.AppendData(serverNonce);
        return SrapClient.NearbyCode(hash.GetHashAndReset());
    }

    internal static (WindowsLinkMessage Kind, Guid Id, int Length) Header(ReadOnlySpan<byte> header)
    {
        var kind = (WindowsLinkMessage)header[0];
        Guid id = new(header.Slice(1, 16));
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[17..]);
        int limit = kind switch
        {
            WindowsLinkMessage.Hello => 1024,
            WindowsLinkMessage.Reveal => 32,
            WindowsLinkMessage.Approve or WindowsLinkMessage.Watch or WindowsLinkMessage.Result => 1,
            WindowsLinkMessage.Ready or WindowsLinkMessage.Disconnect or WindowsLinkMessage.Revoke or
                WindowsLinkMessage.Stop or WindowsLinkMessage.GetIcon or WindowsLinkMessage.Heartbeat => 0,
            WindowsLinkMessage.Catalog => MaxCatalog,
            WindowsLinkMessage.Icon => MaxIcon,
            WindowsLinkMessage.Start => 17,
            WindowsLinkMessage.Pcm => MaxPcm,
            WindowsLinkMessage.FileRequest or WindowsLinkMessage.FileItem => WindowsFileLane.MaxRequest,
            WindowsLinkMessage.FileInfo or WindowsLinkMessage.FilePage or WindowsLinkMessage.FilePlan or
                WindowsLinkMessage.FileChunk or WindowsLinkMessage.FileSaved => WindowsFileLane.ChunkSize,
            WindowsLinkMessage.FileDigest => 32,
            WindowsLinkMessage.FileError => 1,
            WindowsLinkMessage.FileAck or WindowsLinkMessage.FileDone or WindowsLinkMessage.FileCancel or WindowsLinkMessage.FileSettings => 0,
            WindowsLinkMessage.RelayOffer => 1024,
            WindowsLinkMessage.RelayOfferReply => 1,
            _ => WindowsFileLane.ChunkSize
        };
        if (header[0] == 0 || length < 0 || length > limit)
            throw new InvalidDataException("Invalid Windows Link frame.");
        if (kind > WindowsLinkMessage.RelayOfferReply) return (kind, id, length);
        bool global = kind is >= WindowsLinkMessage.Hello and <= WindowsLinkMessage.Revoke or WindowsLinkMessage.Heartbeat;
        bool variable = kind is WindowsLinkMessage.Hello or WindowsLinkMessage.Catalog or WindowsLinkMessage.Icon or WindowsLinkMessage.Pcm or WindowsLinkMessage.RelayOffer;
        variable |= kind is WindowsLinkMessage.FileRequest or WindowsLinkMessage.FileInfo or WindowsLinkMessage.FilePage or
            WindowsLinkMessage.FilePlan or WindowsLinkMessage.FileItem or WindowsLinkMessage.FileChunk or WindowsLinkMessage.FileSaved;
        if ((global != (id == Guid.Empty)) || (!variable && length != limit) ||
            (kind == WindowsLinkMessage.Pcm && (length == 0 || length % 4 != 0)))
            throw new InvalidDataException("Invalid Windows Link frame.");
        return (kind, id, length);
    }

    internal static async ValueTask WriteAsync(SslStream stream, WindowsLinkMessage kind, Guid id, ReadOnlyMemory<byte> payload,
        CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(HeaderSize + payload.Length);
        try
        {
            buffer[0] = (byte)kind;
            id.TryWriteBytes(buffer.AsSpan(1, 16));
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(17, 4), payload.Length);
            payload.Span.CopyTo(buffer.AsSpan(HeaderSize));
            await stream.WriteAsync(buffer.AsMemory(0, HeaderSize + payload.Length), token).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static byte[] Advertisement(bool query, int port, byte[] fingerprint, string name)
    {
        int count = Utf8.GetByteCount(name);
        byte[] packet = new byte[40 + count];
        "SRWL"u8.CopyTo(packet);
        packet[4] = Version;
        packet[5] = query ? (byte)1 : (byte)2;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), checked((ushort)port));
        fingerprint.CopyTo(packet, 8);
        Utf8.GetBytes(name, packet.AsSpan(40));
        return packet;
    }

    internal static (bool Query, int Port, string Id, string Name)? ReadAdvertisement(ReadOnlySpan<byte> packet)
    {
        if (packet.Length is < 41 or > 296 || !packet[..4].SequenceEqual("SRWL"u8) ||
            packet[5] is not (1 or 2)) return null;
        int port = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]);
        if (port == 0) return null;
        try { return (packet[5] == 1, port, Convert.ToHexString(packet.Slice(8, 32)), Name(Utf8.GetString(packet[40..]))); }
        catch (ArgumentException) { return null; }
    }

    internal static WindowsLinkSettings Load(string path, bool requireValid = false)
    {
        bool exists = File.Exists(path);
        try
        {
            if (exists && new FileInfo(path).Length <= 2 * 1024 * 1024)
            {
                var saved = JsonSerializer.Deserialize(File.ReadAllBytes(path), WindowsLinkJson.Default.WindowsLinkSettings);
                if (saved is { Trusted.Length: <= MaxPeers } && saved.Trusted.All(IsTrust) &&
                    saved.Trusted.Select(peer => peer.Id).Distinct(StringComparer.Ordinal).Count() == saved.Trusted.Length)
                {
                    if ((saved.RelayEndpoint == null && saved.RelayToken == null && saved.RelayCertFingerprint == null) ||
                        (WindowsLinkRelayTransport.IsValidEndpoint(saved.RelayEndpoint) &&
                         WindowsLinkRelayTransport.IsValidToken(saved.RelayToken) &&
                         (saved.RelayCertFingerprint == null || WindowsLinkRelayTransport.IsValidFingerprint(saved.RelayCertFingerprint))))
                        return saved with
                        {
                            Name = Name(saved.Name),
                            RelayCertFingerprint = saved.RelayCertFingerprint?.ToUpperInvariant()
                        };
                    // A broken optional relay setting must not discard existing LAN pairings.
                    if (!requireValid) return saved with { Name = Name(saved.Name), RelayEndpoint = null, RelayToken = null, RelayCertFingerprint = null };
                }
            }
        }
        catch (Exception error) when (!requireValid && (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException))
        { ExceptionDiagnostics.Record("WindowsLink.Settings", error); }
        if (requireValid && exists) throw new InvalidDataException("Existing Windows Link settings could not be loaded.");
        string machine = Label(Environment.MachineName);
        return new(false, machine.Length == 0 ? "Windows" : machine, []);

        static bool IsTrust(WindowsLinkTrust? trust) => trust != null && SrapInvite.IsFingerprint(trust.Id) &&
            trust.Id == trust.Id.ToUpperInvariant() && Name(trust.Name) == trust.Name &&
            (trust.ReceiveFolder?.Length ?? 0) <= WindowsFileTree.MaxFolderPath;
    }
}

internal sealed class WindowsLinkReader
{
    private readonly byte[] _header = new byte[WindowsLinkProtocol.HeaderSize];
    private byte[] _data = [];

    internal async ValueTask<(WindowsLinkMessage Kind, Guid Id, ReadOnlyMemory<byte> Data)> ReadAsync(SslStream stream, CancellationToken token)
    {
        await stream.ReadExactlyAsync(_header, token).ConfigureAwait(false);
        var (kind, id, length) = WindowsLinkProtocol.Header(_header);
        if (_data.Length < length) _data = new byte[Math.Max(length, WindowsLinkProtocol.MaxPcm)];
        await stream.ReadExactlyAsync(_data.AsMemory(0, length), token).ConfigureAwait(false);
        return (kind, id, _data.AsMemory(0, length));
    }
}
