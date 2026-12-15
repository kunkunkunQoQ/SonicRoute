using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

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

internal sealed record WindowsLinkRelayConfig(string Endpoint, string Token, string? CertificateFingerprint = null)
{
    public override string ToString() => $"WindowsLinkRelayConfig(Endpoint={Endpoint}, Pinned={CertificateFingerprint != null})";
}

internal enum WindowsLinkRelayProbeStatus { Ok, Unreachable, CertificateUntrusted, CertificateMismatch, KeyRejected }

internal readonly record struct WindowsLinkRelayProbeResult(WindowsLinkRelayProbeStatus Status, int LatencyMs = 0);

internal enum WindowsLinkRelayHealth { Unconfigured, Idle, Ready, CertificateError, AuthFailed, Unreachable }

internal sealed class WindowsLinkRelayLeaseExpiredException() : IOException("Relay rendezvous lease expired.");

internal sealed class WindowsLinkRelayAuthException() : IOException("Relay server rejected the configured key.");

internal static class WindowsLinkRelayTransport
{
    internal const int DefaultPort = 41443;
    internal const int MinTokenLength = 8, MaxTokenLength = 256;
    private const byte DialRole = 1, ListenRole = 2, ProbeRole = 3;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static ReadOnlySpan<byte> SecretDerivationPrefix => "SonicRoute-WLR1-Secret\0"u8;

    internal static bool IsValidEndpoint(string? endpoint) => TryEndpoint(endpoint, out _, out _);

    internal static bool IsLegacyHexToken(string? token) => token is { Length: 64 }
        && token.All(char.IsAsciiHexDigit);

    internal static bool IsValidFingerprint(string? fingerprint) => fingerprint is { Length: 64 }
        && fingerprint.All(char.IsAsciiHexDigit);

    internal static bool IsValidToken(string? token)
    {
        if (token is not { Length: >= MinTokenLength and <= MaxTokenLength }) return false;
        if (char.IsWhiteSpace(token[0]) || char.IsWhiteSpace(token[^1])) return false;
        foreach (char c in token)
            if (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) return false;
        return true;
    }

    internal static bool TryNormalizeFingerprint(string? input, out string? canonical)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            canonical = null;
            return true;
        }
        Span<char> buffer = stackalloc char[64];
        int count = 0;
        foreach (char c in input)
        {
            if (c == ':' || char.IsWhiteSpace(c)) continue;
            if (!char.IsAsciiHexDigit(c) || count >= 64) { canonical = null; return false; }
            buffer[count++] = char.ToUpperInvariant(c);
        }
        if (count != 64) { canonical = null; return false; }
        canonical = new string(buffer);
        return true;
    }

    internal static string ShortFingerprint(string fingerprint) =>
        fingerprint.Length >= 12 ? $"{fingerprint[..8]}…{fingerprint[^4..]}" : fingerprint;

    internal static bool TryNormalizeEndpoint(string? input, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(input)) return false;
        string text = input.Trim();
        foreach (string prefix in new[] { "tls://", "https://", "http://" })
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[prefix.Length..];
                break;
            }
        }
        if (text.EndsWith('/')) text = text[..^1];
        if (text.Length == 0 || text.Contains('/') || text.Contains('?') || text.Contains('#') || text.Contains('@'))
            return false;
        if (text[0] == '[' && text[^1] == ']')
            text = $"{text}:{DefaultPort}";
        else if (!text.Contains(':'))
            text = $"{text}:{DefaultPort}";
        if (!TryEndpoint(text, out string host, out int port)) return false;
        canonical = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        return true;
    }

    internal static bool TryParseConnectionUri(string? input, out WindowsLinkRelayConfig config)
    {
        config = null!;
        if (string.IsNullOrWhiteSpace(input)) return false;
        string text = input.Trim();
        const string scheme = "sr-relay://";
        if (!text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        string rest = text[scheme.Length..];
        int hash = rest.IndexOf('#');
        if (hash <= 0 || hash == rest.Length - 1) return false;
        string authorityAndQuery = rest[..hash];
        string rawSecret = rest[(hash + 1)..];
        string token;
        try { token = Uri.UnescapeDataString(rawSecret).Trim(); }
        catch (UriFormatException) { return false; }
        if (!IsValidToken(token)) return false;

        string? fingerprint = null;
        string authority = authorityAndQuery;
        int queryIndex = authorityAndQuery.IndexOf('?');
        if (queryIndex >= 0)
        {
            authority = authorityAndQuery[..queryIndex];
            string query = authorityAndQuery[(queryIndex + 1)..];
            foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) return false;
                string key = part[..eq];
                string value = part[(eq + 1)..];
                if (!key.Equals("fp", StringComparison.OrdinalIgnoreCase)) return false;
                if (!TryNormalizeFingerprint(value, out fingerprint) || fingerprint == null) return false;
            }
        }
        if (authority.EndsWith('/')) authority = authority[..^1];
        if (!TryNormalizeEndpoint(authority, out string endpoint)) return false;
        config = new WindowsLinkRelayConfig(endpoint, token, fingerprint);
        return true;
    }

    internal static string FormatConnectionUri(string endpoint, string token, string? certFingerprint = null)
    {
        Validate(endpoint, token, certFingerprint);
        string fpQuery = certFingerprint != null ? "?fp=" + certFingerprint.ToUpperInvariant() : "";
        return $"sr-relay://{endpoint}{fpQuery}#{Uri.EscapeDataString(token)}";
    }

    internal static void Validate(string endpoint, string token, string? certFingerprint = null)
    {
        if (!IsValidEndpoint(endpoint)) throw new FormatException("Expected a relay hostname:port or [IPv6]:port.");
        if (!IsValidToken(token)) throw new FormatException("Expected a relay key of 8 to 256 characters.");
        if (certFingerprint != null && !IsValidFingerprint(certFingerprint))
            throw new FormatException("Expected a 64-character SHA-256 certificate fingerprint.");
    }

    internal static void DeriveWireSecret(string token, Span<byte> destination)
    {
        if (destination.Length != 32) throw new ArgumentException("Expected a 32-byte destination buffer.", nameof(destination));
        if (!IsValidToken(token)) throw new ArgumentException("Invalid relay key.", nameof(token));
        if (IsLegacyHexToken(token))
        {
            Convert.FromHexString(token.AsSpan(), destination, out _, out _);
            return;
        }
        byte[] utf8 = Utf8.GetBytes(token);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(SecretDerivationPrefix);
            hash.AppendData(utf8);
            hash.TryGetHashAndReset(destination, out _);
        }
        finally { CryptographicOperations.ZeroMemory(utf8); }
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

    private static SslClientAuthenticationOptions CreateTlsOptions(string host, byte[]? pinnedCertHash)
    {
        if (pinnedCertHash == null)
        {
            // No custom trust callback: Schannel validates the chain and the configured host.
            return new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online
            };
        }
        return new SslClientAuthenticationOptions
        {
            TargetHost = host,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, certificate, _, _) => MatchesPinnedCertificate(certificate, pinnedCertHash)
        };
    }

    private static bool MatchesPinnedCertificate(X509Certificate? certificate, byte[] expectedSha256)
    {
        if (certificate == null) return false;
        try
        {
            byte[] raw = certificate.GetRawCertData();
            using var parsed = X509CertificateLoader.LoadCertificate(raw);
            var now = DateTime.UtcNow;
            if (now < parsed.NotBefore.ToUniversalTime() || now > parsed.NotAfter.ToUniversalTime()) return false;
            Span<byte> actual = stackalloc byte[32];
            SHA256.HashData(raw, actual);
            return CryptographicOperations.FixedTimeEquals(actual, expectedSha256);
        }
        catch { return false; }
    }

    internal static async Task<WindowsLinkRelayConnection> ConnectAsync(string endpoint, string token,
        string ownId, string peerId, bool outgoing, CancellationToken cancellationToken, string? certFingerprint = null)
    {
        if (!TryEndpoint(endpoint, out string host, out int port) || !IsValidToken(token)
            || !IsValidFingerprint(ownId) || !IsValidFingerprint(peerId) || ownId.Equals(peerId, StringComparison.OrdinalIgnoreCase)
            || (certFingerprint != null && !IsValidFingerprint(certFingerprint)))
            throw new ArgumentException("Invalid Windows Link relay configuration or peer.");
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? pinnedHash = certFingerprint != null ? Convert.FromHexString(certFingerprint) : null;
        var client = new TcpClient { NoDelay = true };
        SslStream? stream = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await client.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
            stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await stream.AuthenticateAsClientAsync(CreateTlsOptions(host, pinnedHash), deadline.Token).ConfigureAwait(false);
            byte[] header = new byte[101];
            try
            {
                "WLR1"u8.CopyTo(header);
                header[4] = outgoing ? DialRole : ListenRole;
                Convert.FromHexString(ownId.AsSpan(), header.AsSpan(5, 32), out _, out _);
                Convert.FromHexString(peerId.AsSpan(), header.AsSpan(37, 32), out _, out _);
                DeriveWireSecret(token, header.AsSpan(69, 32));
                await stream.WriteAsync(header, deadline.Token).ConfigureAwait(false);
            }
            finally { CryptographicOperations.ZeroMemory(header); }
            var waitStart = Stopwatch.StartNew();
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            var match = new byte[1];
            try
            {
                await stream.ReadExactlyAsync(match, deadline.Token).ConfigureAwait(false);
            }
            catch (EndOfStreamException) when (!outgoing && waitStart.Elapsed < TimeSpan.FromSeconds(5))
            {
                throw new WindowsLinkRelayAuthException();
            }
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

    internal static async Task<WindowsLinkRelayProbeResult> ProbeAsync(string endpoint, string token,
        string? certFingerprint, CancellationToken cancellationToken)
    {
        if (!TryEndpoint(endpoint, out string host, out int port) || !IsValidToken(token)
            || (certFingerprint != null && !IsValidFingerprint(certFingerprint)))
            throw new ArgumentException("Invalid Windows Link relay configuration.");
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? pinnedHash = certFingerprint != null ? Convert.FromHexString(certFingerprint) : null;
        using var client = new TcpClient { NoDelay = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var sw = Stopwatch.StartNew();
        SslStream? stream = null;
        bool tlsReady = false;
        try
        {
            await client.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
            stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await stream.AuthenticateAsClientAsync(CreateTlsOptions(host, pinnedHash), deadline.Token).ConfigureAwait(false);
            tlsReady = true;
            byte[] header = new byte[101];
            try
            {
                "WLR1"u8.CopyTo(header);
                header[4] = ProbeRole;
                RandomNumberGenerator.Fill(header.AsSpan(5, 32));
                header[5] |= 1; // ensure non-zero
                for (int i = 0; i < 32; i++) header[37 + i] = (byte)~header[5 + i];
                DeriveWireSecret(token, header.AsSpan(69, 32));
                await stream.WriteAsync(header, deadline.Token).ConfigureAwait(false);
            }
            finally { CryptographicOperations.ZeroMemory(header); }
            var reply = new byte[1];
            await stream.ReadExactlyAsync(reply, deadline.Token).ConfigureAwait(false);
            return reply[0] == 1
                ? new(WindowsLinkRelayProbeStatus.Ok, (int)Math.Max(1, sw.ElapsedMilliseconds))
                : new(WindowsLinkRelayProbeStatus.KeyRejected);
        }
        catch (AuthenticationException)
        {
            return new(pinnedHash != null
                ? WindowsLinkRelayProbeStatus.CertificateMismatch
                : WindowsLinkRelayProbeStatus.CertificateUntrusted);
        }
        catch (EndOfStreamException) when (tlsReady)
        {
            return new(WindowsLinkRelayProbeStatus.KeyRejected);
        }
        catch (IOException) when (tlsReady && !cancellationToken.IsCancellationRequested && !deadline.IsCancellationRequested)
        {
            return new(WindowsLinkRelayProbeStatus.KeyRejected);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is SocketException or IOException or OperationCanceledException)
        {
            return new(WindowsLinkRelayProbeStatus.Unreachable);
        }
        finally
        {
            stream?.Dispose();
        }
    }
}
