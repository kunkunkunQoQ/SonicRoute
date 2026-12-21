using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static async Task SrapBrowseRecoveryAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        using var identity = new SrapIdentity(directory);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = SrapFixtureCertificate(signer);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        string pin = Convert.ToHexString(SHA256.HashData(signer.ExportSubjectPublicKeyInfo()));
        string parent = Guid.NewGuid().ToString("N");
        var accept = AcceptSrapFixtureAsync(listener, cert, identity.Fingerprint, parent,
            [new JsonObject { ["id"] = "volume.device", ["state"] = "available" }], ct);
        using var session = await new SrapClient(identity).ConnectAsync(endpoint, pin, ct);
        using var peer = await accept;
        var store = new AndroidPhoneStore(Path.Combine(directory, "android-phone.json"));
        var profile = store.RegisterApp(pin, endpoint, store.ManagementRevision);
        bool lan = false;
        int starts = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedOffline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<bool> Watch([EnumeratorCancellation] CancellationToken active)
        {
            if (Interlocked.Increment(ref starts) == 1)
            {
                first.TrySetResult();
                await finishFirst.Task.WaitAsync(active);
                yield break;
            }
            second.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, active); }
            finally { stopped.TrySetResult(); }
        }
        bool HasLan()
        {
            bool available = Volatile.Read(ref lan);
            if (!available) checkedOffline.TrySetResult();
            return available;
        }
        await using var transport = new SrapPhoneTransport(store, directory, Watch, HasLan);
        var device = transport.Admit(profile, session);
        transport.Start();
        await first.Task.WaitAsync(ct);
        transport.OnNetworkAddressChanged();
        finishFirst.TrySetResult();
        await checkedOffline.Task.WaitAsync(ct);
        Check(starts == 1, "a network event during a failing browse does not rearm an offline LAN");
        Volatile.Write(ref lan, true);
        transport.OnNetworkAddressChanged();
        await second.Task.WaitAsync(ct);
        Check(starts == 2, "the next usable network event re-registers the terminated DNS-SD browse");
        transport.OnNetworkAddressChanged();
        transport.OnNetworkAddressChanged();
        var reading = session.ReadVolumeAsync(ct);
        var request = await SrapClient.ReadAsync(peer, ct);
        await SrapClient.WriteAsync(peer, "response", new() { ["status"] = "done",
            ["result"] = new JsonObject { ["scope"] = "system_media", ["percent"] = 20 } }, ct, SrapClient.Text(request, "id"), parent);
        Check(starts == 2 && ReferenceEquals(transport.Session(device), session) && (await reading).GetProperty("percent").GetInt32() == 20,
            "further network events preserve one browser and the original responsive mutual TLS session");
        var downgraded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Seed only the interrupted viewer marker. The connection and capability updates use real TLS.
        var mirrors = (Dictionary<string, (string Pin, long Expires)>)typeof(SrapPhoneTransport)
            .GetField("interruptedMirrors", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(transport)!;
        mirrors[profile.Id] = (pin, Environment.TickCount64 + 45_000);
        Check(!transport.TakeMirrorRecovery(profile.Id, device) && mirrors.ContainsKey(profile.Id),
            "reconnect preserves the pending viewer while sharing.prompt is unavailable");
        session.CapabilitiesChanged += () => downgraded.TrySetResult();
        await SrapClient.WriteAsync(peer, "capabilities", new() { ["capabilityRevision"] = 2,
            ["entries"] = new JsonArray(new JsonObject { ["id"] = "volume.device", ["state"] = "needs_authorization" },
                new JsonObject { ["id"] = "sharing.prompt", ["state"] = "available", ["scope"] = "local_confirmation" }) },
            ct, session: parent);
        await downgraded.Task.WaitAsync(ct);
        Check(!transport.TakeMirrorRecovery(profile.Id, device with { }) &&
            transport.TakeMirrorRecovery(profile.Id, device) && !transport.TakeMirrorRecovery(profile.Id, device),
            "only the live attachment can claim one recovery after a delayed sharing capability");
        mirrors[profile.Id] = (pin, Environment.TickCount64 - 1);
        Check(!transport.TakeMirrorRecovery(profile.Id, device) && mirrors.Count == 0,
            "expired mirror recovery never prompts the phone");
        mirrors[profile.Id] = (new string('0', 64), Environment.TickCount64 + 45_000);
        Check(!transport.TakeMirrorRecovery(profile.Id, device) && mirrors.Count == 0,
            "a different phone fingerprint cannot inherit viewer recovery");
        bool declinedLocally = false;
        try { await session.ReadVolumeAsync(ct); }
        catch (SrapException error) when (error.Code == "unsupported") { declinedLocally = true; }
        Check(declinedLocally && !session.Token.IsCancellationRequested && ReferenceEquals(transport.Session(device), session),
            "a newer capability revision disables volume operations while preserving the paired session");
        transport.RevokeTrust(profile.Id, pin);
        await stopped.Task.WaitAsync(ct);
        transport.OnNetworkAddressChanged();
        Check(starts == 2 && store.Profile.AppTrustRevoked && transport.Resolve(store.Profile) == null && session.Token.IsCancellationRequested,
            "revocation cancels the registration and later network changes cannot reattach the peer");
        await SrapReconnectChecksAsync(directory);
        Console.WriteLine($"PASS {_checks} SRAP browse recovery checks");
    }

    private static async Task SrapReconnectChecksAsync(string directory)
    {
        using var identity = new SrapIdentity(directory);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = SrapFixtureCertificate(signer);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        string pin = Convert.ToHexString(SHA256.HashData(signer.ExportSubjectPublicKeyInfo()));
        var store = new AndroidPhoneStore(Path.Combine(directory, "reconnect.json"));
        var profile = store.RegisterApp(pin, endpoint, store.ManagementRevision);
        static AndroidMdnsService Advertise(IPEndPoint address) =>
            new("sr-test", AndroidMdnsDiscovery.AppType, address.ToString());
        async IAsyncEnumerable<bool> Watch([EnumeratorCancellation] CancellationToken active)
        {
            await Task.Delay(Timeout.Infinite, active);
            yield break;
        }
        Task<System.Net.Security.SslStream> Accept(TcpListener socket) =>
            AcceptSrapFixtureAsync(socket, cert, identity.Fingerprint, Guid.NewGuid().ToString("N"),
                [new JsonObject { ["id"] = "volume.device", ["state"] = "available" }], ct);

        await using (var manual = new SrapPhoneTransport(store, directory, Watch, discoverServices: _ =>
            Task.FromResult<IReadOnlyList<AndroidMdnsService>>([Advertise(endpoint), Advertise(endpoint)])))
        {
            var dial = manual.ReconnectAsync(profile, ct);
            (await listener.AcceptSocketAsync(ct)).Dispose();
            var accepted = Accept(listener);
            var device = await dial;
            using var peer = await accepted;
            Check(ReferenceEquals(manual.Resolve(profile), device) && !listener.Pending(),
                "manual reconnect retries a freshly advertised saved endpoint after a transient failure");
        }

        var searching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = new TaskCompletionSource<IReadOnlyList<AndroidMdnsService>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var pending = new SrapPhoneTransport(store, directory, Watch, discoverServices: active =>
            { searching.SetResult(); return shared.Task.WaitAsync(active); }))
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Changed += () => { if (!pending.IsDialing(profile.Id)) idle.TrySetResult(); };
            pending.Start();
            (await listener.AcceptSocketAsync(ct)).Dispose();
            await searching.Task.WaitAsync(ct);
            store.SetDisconnected(profile.LastDevice!, true);
            await idle.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Check(!shared.Task.IsCompleted && pending.Resolve(store.Profile) == null,
                "manual disconnect stops this profile's dial without waiting for shared SRAP discovery");
            shared.SetResult([]);
        }
        store.SetDisconnected(profile.LastDevice!, false);
        using var moved = new TcpListener(IPAddress.Loopback, 0);
        moved.Start();
        var next = (IPEndPoint)moved.LocalEndpoint;
        int discoveries = 0;
        var lastSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IReadOnlyList<AndroidMdnsService>> Discover(CancellationToken active)
        {
            int number = Interlocked.Increment(ref discoveries);
            if (number == 3)
            {
                lastSearch.TrySetResult();
                await finish.Task.WaitAsync(active);
            }
            return number > 3 ? [Advertise(next)] : [];
        }
        await using var auto = new SrapPhoneTransport(store, directory, Watch, discoverServices: Discover);
        var online = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        auto.Changed += () =>
        {
            if (!auto.IsDialing(profile.Id) && auto.Resolve(store.Profile) != null) online.TrySetResult();
        };
        auto.Start();
        for (int i = 0; i < 3; i++) (await listener.AcceptSocketAsync(ct)).Dispose();
        await lastSearch.Task.WaitAsync(ct);
        auto.OnNetworkAddressChanged();
        auto.OnNetworkAddressChanged();
        await Task.Delay(150, ct);
        finish.SetResult();
        (await listener.AcceptSocketAsync(ct)).Dispose();
        using var connected = await Accept(moved);
        await online.Task.WaitAsync(ct);
        Check(discoveries == 4 && store.Profile.LastAppAddress == next.ToString() && !store.Profile.AppTrustRevoked,
            "coalesced recovery saves the new port after mutual TLS");
    }
}
