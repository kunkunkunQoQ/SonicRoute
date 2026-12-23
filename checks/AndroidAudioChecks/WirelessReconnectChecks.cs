using System.Net;
using System.Net.Sockets;
using System.Reflection;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static async Task CheckReconnectRetriesAsync()
    {
        const string type = AndroidWirelessConnection.ConnectType;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        foreach (var mode in new[] { "late listener", "first handshake fails", "late service", "incoming hint", "no service",
            "offline port", "handshake rejected", "tls explicit rejected", "tls post-stls closed", "tls port closed after first",
            "external failed to authenticate", "wrong identity", "wrong user", "timeout", "cancel", "repurposed port", "unverified rejection" })
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            string address = listener.Server.LocalEndPoint!.ToString()!;
            if (mode is not ("late listener" or "offline port")) listener.Server.Listen(12);
            var saved = new AndroidDevice(address, "Fixture", "offline", true, "test-phone") { AndroidUserId = 0 };
            var progress = new WirelessReconnectAttempt();
            using var stale = new TcpListener(IPAddress.Loopback, 0);
            if (mode == "repurposed port")
            {
                stale.Start();
                saved = saved with { Serial = stale.LocalEndpoint.ToString()! };
            }
            int dials = 0, browses = 0, waits = 0;
            var clock = new PairingTestClock();
            using var user = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            IReadOnlyList<AndroidDevice> list = [];
            var wireless = new AndroidWirelessConnection((ct, args) =>
            {
                ct.ThrowIfCancellationRequested();
                if (args[0] == "mdns") return Task.FromResult("");
                if (mode == "repurposed port" && args[0] == "connect" && args[1] == saved.Serial)
                    throw new InvalidDataException("Old address no longer speaks ADB.");
                if (args[0] != "connect" || args[1] != address) throw new InvalidOperationException("Unexpected command");
                ++dials;
                if ((mode == "first handshake fails" && dials == 1) || mode == "handshake rejected") throw new IOException("Transient");
                if (mode is "tls explicit rejected" or "unverified rejection") throw new AdbTlsAuthenticationException("TLS alert", isExplicitAlert: true);
                if (mode == "tls post-stls closed") throw new AdbTlsAuthenticationException("TLS closed", isExplicitAlert: false);
                if (mode == "tls port closed after first")
                {
                    if (dials == 1) listener.Stop();
                    throw new AdbTlsAuthenticationException("TLS closed", isExplicitAlert: false);
                }
                if (mode == "external failed to authenticate") return Task.FromResult("failed to authenticate to " + address);
                if (mode != "timeout") list = [saved with { Serial = address, State = "device", HardwareId = mode == "wrong identity" ? "other" : saved.HardwareId,
                    AndroidUserId = mode == "wrong user" ? 10 : 0 }];
                return Task.FromResult("connected to " + address);
            }, (delay, ct) =>
            {
                ++waits;
                if (mode == "cancel") user.Cancel();
                clock.Advance(delay);
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }, timeProvider: clock);
            Func<CancellationToken, Task<IReadOnlyList<AndroidDevice>>> read = _ => Task.FromResult(list);
            Func<CancellationToken, Task<IReadOnlyList<AndroidMdnsService>>> browse = _ =>
            {
                if (++browses == 1 && mode == "late listener") listener.Server.Listen(12);
                if (mode == "incoming hint") progress.LatestAddress = address;
                bool missing = mode is "incoming hint" or "no service" or "cancel" or "unverified rejection" || mode == "late service" && browses < 3;
                return Task.FromResult<IReadOnlyList<AndroidMdnsService>>(missing ? [] : [new("adb-test-phone-XYZ", type, address)]);
            };
            typeof(AndroidWirelessConnection).GetField("_devices", fields)!.SetValue(wireless, read);
            typeof(AndroidWirelessConnection).GetField("_browseConnections", fields)!.SetValue(wireless, browse);
            if (mode is "late service" or "incoming hint" or "no service" or "cancel" or "tls explicit rejected" or "tls post-stls closed" or "tls port closed after first" or "external failed to authenticate")
                saved = saved with { Serial = "adb-test-phone-old." + type };
            try
            {
                var result = await wireless.ReconnectAsync(saved, null, user.Token, attempt: progress);
                Check(mode is "late listener" or "first handshake fails" or "late service" or "incoming hint" or "repurposed port"
                    && result.Device.State == "device" && dials == (mode == "first handshake fails" ? 2 : 1)
                    && result.Device.Serial == address && waits == (mode == "late service" ? 2 : mode is "incoming hint" or "repurposed port" ? 0 : 1),
                    mode + " recovers without another action");
            }
            catch (IOException ex) when (AndroidError.TryGetCode(ex, out var code))
            {
                Check(mode switch
                {
                    "no service" => code == AndroidErrorCode.WifiServiceMissing && browses == 3 && dials == 0,
                    "offline port" => code == AndroidErrorCode.WifiEndpointUnreachable && dials == 0,
                    "handshake rejected" => code == AndroidErrorCode.WifiHandshakeFailed && dials == 3,
                    "tls explicit rejected" or "external failed to authenticate" => code == AndroidErrorCode.WifiTlsRejected && AndroidError.IsTrustConfirmed(ex) && dials == 1 && waits == 0,
                    "tls post-stls closed" => code == AndroidErrorCode.WifiTlsRejected && AndroidError.IsTrustConfirmed(ex) && dials == 2 && waits == 1,
                    "tls port closed after first" => code != AndroidErrorCode.WifiTlsRejected && !AndroidError.IsTrustConfirmed(ex),
                    "unverified rejection" => !AndroidError.IsTrustConfirmed(ex) && dials == 1 && browses == 3,
                    "wrong identity" or "wrong user" => code == AndroidErrorCode.WifiIdentityConflict && dials == 1 && waits == 0,
                    "timeout" => code == AndroidErrorCode.WifiTransportTimeout && dials == 1,
                    _ => false
                }, mode + " is bounded and classified");
            }
            catch (OperationCanceledException) when (mode == "cancel" && !deadline.IsCancellationRequested)
            { Check(browses == 1 && dials == 0, "caller cancellation stops the next discovery round"); }
        }
    }

    private static async Task CheckSharedReconnectAsync(string runtime)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var response = new TaskCompletionSource<IReadOnlyList<AndroidDevice>>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string address = "127.0.0.1:47881";
        var saved = new AndroidDevice(address, "Test", "offline", true, "test-phone", "live") { AndroidUserId = 10 };
        var transport = new PairingFixtureTransport { User = 10 };
        transport.HardwareIds[address] = saved.HardwareId!;
        int reads = 0;
        transport.ReadDevices = ct => { ++reads; return response.Task.WaitAsync(ct); };
        using var adb = new AdbClient(runtime, transport);
        var shared = new AdbTransportDiscovery(adb);
        using var page = new CancellationTokenSource();
        var automatic = shared.ReconnectAsync(saved, address, page.Token, automatic: true);
        var manual = shared.ReconnectAsync(saved, address, token);
        Check(shared.OfferWirelessAddress(saved, address) && !shared.OfferWirelessAddress(saved with { AndroidUserId = 0 }, address),
            "only the same phone and Android user can contribute an in-flight address");
        page.Cancel();
        try { await automatic; } catch (OperationCanceledException) { }
        response.SetResult([saved with { State = "device" }]);
        Check((await manual).Device.AndroidUserId == 10 && reads == 1 && automatic.IsCanceled,
            "closing one page keeps the shared reconnect alive and validates the secondary Android user");

        var discovery = new AndroidDeviceDiscovery(_ => response.Task);
        discovery.Publish([]);
        long revision = discovery.Revision;
        discovery.RetirePendingScan();
        var live = (await response.Task)[0];
        Check(await discovery.PublishReconnectAsync(new(live, [live]), revision, r => r.Device == live, token),
            "a superseding device notification rechecks the same live attachment once");
        var newer = new AndroidDeviceDiscovery(_ => Task.FromResult<IReadOnlyList<AndroidDevice>>([live with { HardwareId = "another" }]));
        newer.RetirePendingScan();
        Check(!await newer.PublishReconnectAsync(new(live, [live]), 0, _ => true, token), "a replacement cannot satisfy the same recovery");

        response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = shared.ReconnectAsync(saved, address, token);
        shared.CancelReconnect(saved);
        try { await stopped; } catch (OperationCanceledException) { }
        Check(stopped.IsCanceled && !shared.OfferWirelessAddress(saved, address), "explicit disconnection cancels all recovery work");

        // A transient getprop failure must expire even if this transport generation stays listed.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = server.LocalEndpoint.ToString()!;
        var fixture = new PairingFixtureTransport
        {
            Devices = [new(endpoint, "Fixture", "device", true, TransportId: "retained")]
        };
        fixture.HardwareIds[endpoint] = "fixture-retained";
        fixture.AndroidIds[endpoint] = "1111222233334444";
        using var retained = new AdbClient(runtime, fixture);
        var snapshot = await retained.DevicesAsync(token);
        fixture.IdentityReads.Clear();
        fixture.FirstIdentityReadFailures.Add(endpoint);
        var wireless = new AndroidWirelessConnection(retained);
        Func<CancellationToken, Task<IReadOnlyList<AndroidMdnsService>>> empty = _ => Task.FromResult<IReadOnlyList<AndroidMdnsService>>([]);
        typeof(AndroidWirelessConnection).GetField("_browseConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(wireless, empty);
        var verified = await wireless.ReconnectAsync(snapshot[0], endpoint, token, snapshot);
        Check(verified.Device == snapshot[0] && fixture.IdentityReads[endpoint] == 2,
            "transient identity confirmation is retried on the same live transport");
    }
}
