using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SonicRoute.Native.Product;

string? fixtureHome = Environment.GetEnvironmentVariable("SONICROUTE_RELAY_TEST_HOME");
if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(fixtureHome)
    || fixtureHome != Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
    throw new InvalidOperationException("Run this test through run.sh to use a temporary Linux trust store.");

string local = new('A', 64), remote = new('B', 64), token = new('C', 64);
Require(new[] { "localhost:443", "relay.example:1234", "127.0.0.1:65535", "[::1]:9999" }
    .All(WindowsLinkRelayTransport.IsValidEndpoint), "valid endpoints");
Require(new[] { "https://relay.example:443", "x:0", "x:65536", "u@x:42", "x/a:42",
    "::1:9000", "[::1]", "x :33", "x:443?q", "x:12#p", "bad-.org:44" }
    .All(endpoint => !WindowsLinkRelayTransport.IsValidEndpoint(endpoint)), "reject malformed endpoints");
Require(WindowsLinkRelayTransport.IsValidToken(token)
    && WindowsLinkRelayTransport.IsValidToken("my-home-relay-2026")
    && !WindowsLinkRelayTransport.IsValidToken("short")
    && !WindowsLinkRelayTransport.IsValidToken("bad\nsecret")
    && WindowsLinkRelayTransport.IsLegacyHexToken(token)
    && !WindowsLinkRelayTransport.IsLegacyHexToken(new string('G', 64)), "validate passphrase and legacy hex relay keys");
Require(WindowsLinkRelayTransport.TryNormalizeEndpoint("relay.example.com", out string norm1) && norm1 == "relay.example.com:41443"
    && WindowsLinkRelayTransport.TryNormalizeEndpoint("https://relay.example.com:443/", out string norm2) && norm2 == "relay.example.com:443"
    && WindowsLinkRelayTransport.TryNormalizeEndpoint("[::1]", out string norm3) && norm3 == "[::1]:41443", "normalize shorthand endpoints");
string fpSample = new('D', 64);
string builtUri = WindowsLinkRelayTransport.FormatConnectionUri("203.0.113.10:41443", "my-relay-pass", fpSample);
Require(WindowsLinkRelayTransport.TryParseConnectionUri(builtUri, out var parsedUri)
    && parsedUri.Endpoint == "203.0.113.10:41443" && parsedUri.Token == "my-relay-pass"
    && parsedUri.CertificateFingerprint == fpSample, "round-trip sr-relay:// connection URI");

using var key = ECDsa.Create();
var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
var names = new SubjectAlternativeNameBuilder();
names.AddDnsName("localhost");
request.CertificateExtensions.Add(names.Build());
using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));

using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
store.Open(OpenFlags.ReadWrite);
store.Add(cert);
try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;

    async Task RoundTrip(bool dial)
    {
        using var client = await WindowsLinkRelayTransport.ConnectAsync(
            $"localhost:{port}", token, local, remote, dial, deadline.Token);
        byte[] reply = new byte[1];
        await client.Stream.ReadExactlyAsync(reply, deadline.Token);
        Require(reply[0] == 42, "client preserves the first tunneled byte");
        await client.Stream.WriteAsync(new byte[] { 99 }, deadline.Token);
    }

    async Task Relay(bool dial)
    {
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        using var stream = new SslStream(client.GetStream());
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, deadline.Token);
        byte[] header = new byte[101];
        await stream.ReadExactlyAsync(header, deadline.Token);
        Require(header.AsSpan(0, 4).SequenceEqual("WLR1"u8) && header[4] == (dial ? 1 : 2)
            && Convert.ToHexString(header.AsSpan(5, 32)) == local
            && Convert.ToHexString(header.AsSpan(37, 32)) == remote
            && Convert.ToHexString(header.AsSpan(69, 32)) == token, $"header layout, dial={dial}");
        await stream.WriteAsync(new byte[] { 1, 42 }, deadline.Token);
        byte[] reply = new byte[1];
        await stream.ReadExactlyAsync(reply, deadline.Token);
        Require(reply[0] == 99, "bidirectional tunneled payload");
    }

    await Task.WhenAll(Relay(true), RoundTrip(true));
    await Task.WhenAll(Relay(false), RoundTrip(false));

    async Task RejectHostname()
    {
        try
        {
            using var client = await WindowsLinkRelayTransport.ConnectAsync(
                $"127.0.0.1:{port}", token, local, remote, true, deadline.Token);
            throw new InvalidOperationException("Accepted a certificate for the wrong hostname.");
        }
        catch (AuthenticationException)
        {
            Console.WriteLine("PASS strict certificate hostname validation");
        }
    }

    async Task ObserveRejection()
    {
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        using var stream = new SslStream(client.GetStream());
        try
        {
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, deadline.Token);
            byte[] payload = new byte[1];
            Require(await stream.ReadAsync(payload, deadline.Token) == 0, "no header after hostname mismatch");
        }
        catch (IOException) { } // Connection aborted before any application data.
        catch (AuthenticationException) { }
    }

    await Task.WhenAll(ObserveRejection(), RejectHostname());

    using var cancelWait = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);

    async Task CancelWhileWaitingForMatch()
    {
        try
        {
            using var client = await WindowsLinkRelayTransport.ConnectAsync(
                $"localhost:{port}", token, local, remote, false, cancelWait.Token);
            throw new InvalidOperationException("Connected without a match.");
        }
        catch (OperationCanceledException) when (cancelWait.IsCancellationRequested && !deadline.IsCancellationRequested)
        {
            Console.WriteLine("PASS caller cancels match wait");
        }
    }

    async Task ConfirmCanceledConnectionCloses()
    {
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        using var stream = new SslStream(client.GetStream());
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, deadline.Token);
        await stream.ReadExactlyAsync(new byte[101], deadline.Token);
        cancelWait.Cancel();
        Require(await stream.ReadAsync(new byte[1], deadline.Token) == 0, "canceled match wait closes the socket");
    }

    await Task.WhenAll(ConfirmCanceledConnectionCloses(), CancelWhileWaitingForMatch());

    async Task LeaseExpiry()
    {
        try
        {
            using var client = await WindowsLinkRelayTransport.ConnectAsync(
                $"localhost:{port}", token, local, remote, false, deadline.Token);
            throw new InvalidOperationException("Lease expiry treated as match.");
        }
        catch (WindowsLinkRelayLeaseExpiredException)
        {
            Console.WriteLine("PASS explicit passive lease expiry distinguished from failure");
        }
    }
    async Task ExpireLease()
    {
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        using var stream = new SslStream(client.GetStream());
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, deadline.Token);
        await stream.ReadExactlyAsync(new byte[101], deadline.Token);
        await stream.WriteAsync(new byte[] { 2 }, deadline.Token);
    }
    await Task.WhenAll(ExpireLease(), LeaseExpiry());
}
finally
{
    store.Remove(cert);
}

static void Require(bool success, string description)
{
    if (!success) throw new InvalidOperationException(description);
    Console.WriteLine($"PASS {description}");
}
