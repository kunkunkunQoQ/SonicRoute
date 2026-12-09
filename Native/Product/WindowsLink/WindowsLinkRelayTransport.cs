using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SonicRoute.Native.Product;

// This connection secures only the hop to the configured operator. WindowsLinkPeer
// must still authenticate the remote PC and its fingerprint inside Stream.
internal sealed class WindowsLinkRelayConnection(TcpClient client, SslStream stream) : IDisposable
{
    internal TcpClient Client { get; } = client;
    internal SslStream Stream { get; } = stream;

    public void Dispose()
    {
        try { Stream.Dispose(); }
        finally { Client.Dispose(); }
    }
}

internal sealed class WindowsLinkRelayLeaseExpiredException() : IOException("Relay rendezvous lease expired.");

internal static class WindowsLinkRelayTransport
{
    internal static bool IsValidEndpoint(string? endpoint) => TryEndpoint(endpoint, out _, out _);

    internal static bool IsValidToken(string? token) => token is { Length: 64 }
        && token.All(char.IsAsciiHexDigit);

    internal static void Validate(string endpoint, string token)
    {
        if (!IsValidEndpoint(endpoint)) throw new FormatException("Expected a relay hostname:port or [IPv6]:port.");
        if (!IsValidToken(token)) throw new FormatException("Expected a 256-bit hexadecimal relay key.");
    }

    private static bool TryEndpoint(string? value, out string host, out int port)
    {
        host = "";
        port = 0;
        if (value is not { Length: > 0 and <= 260 }) return false;
        int split = value.LastIndexOf(':');
        if (split <= 0 || !int.TryParse(value.AsSpan(split + 1), NumberStyles.None,
            CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535) return false;
        if (value[0] == '[')
        {
            if (split < 4 || value[split - 1] != ']') return false;
            host = value[1..(split - 1)];
            return !host.Contains('%') && IPAddress.TryParse(host, out var address)
                && address.AddressFamily == AddressFamily.InterNetworkV6;
        }
        host = value[..split];
        if (host.Length > 253) return false;
        // No userinfo, path, URI scheme, query, fragment or implicit port.
        foreach (string label in host.Split('.'))
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-'
                || !label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        return true;
    }

    internal static async Task<WindowsLinkRelayConnection> ConnectAsync(string endpoint, string token,
        string ownId, string peerId, bool outgoing, CancellationToken cancellationToken)
    {
        if (!TryEndpoint(endpoint, out string host, out int port) || !IsValidToken(token)
            || !IsValidToken(ownId) || !IsValidToken(peerId) || ownId.Equals(peerId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid Windows Link relay configuration or peer.");
        cancellationToken.ThrowIfCancellationRequested();
        var client = new TcpClient { NoDelay = true };
        SslStream? stream = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await client.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
            // No custom trust callback: Schannel validates the chain and the configured host.
            stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online
            }, deadline.Token).ConfigureAwait(false);
            byte[] header = new byte[101];
            try
            {
                "WLR1"u8.CopyTo(header);
                header[4] = outgoing ? (byte)1 : (byte)2;
                Convert.FromHexString(ownId.AsSpan(), header.AsSpan(5, 32), out _, out _);
                Convert.FromHexString(peerId.AsSpan(), header.AsSpan(37, 32), out _, out _);
                Convert.FromHexString(token.AsSpan(), header.AsSpan(69, 32), out _, out _);
                await stream.WriteAsync(header, deadline.Token).ConfigureAwait(false);
            }
            finally { CryptographicOperations.ZeroMemory(header); }
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            var match = new byte[1];
            await stream.ReadExactlyAsync(match, deadline.Token).ConfigureAwait(false);
            if (match[0] == 2 && !outgoing) throw new WindowsLinkRelayLeaseExpiredException();
            if (match[0] != 1) throw new IOException("Relay did not match the requested peer.");
            return new(client, stream);
        }
        catch
        {
            try { stream?.Dispose(); }
            finally { client.Dispose(); }
            throw;
        }
    }
}
