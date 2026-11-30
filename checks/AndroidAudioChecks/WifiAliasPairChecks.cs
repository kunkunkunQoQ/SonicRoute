using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private sealed class PairShell(string output, Action closed) : IAdbShellSession
    {
        public Stream OutputStream { get; } = new MemoryStream(Encoding.ASCII.GetBytes(output));
        public Stream InputStream { get; } = new MemoryStream();
        public Stream ErrorStream => Stream.Null;
        public bool HasExited { get; private set; }
        public int? ExitCode => HasExited ? 0 : null;
        public Task<int> WaitForExitAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); HasExited = true; return Task.FromResult(0); }
        public Task CloseInputAsync(CancellationToken token = default) => Task.CompletedTask;
        public void Kill() => HasExited = true;
        public ValueTask DisposeAsync() { closed(); return ValueTask.CompletedTask; }
    }

    private sealed class WifiProofTransport : PairingFixtureTransport, IAdbTransport
    {
        internal int Starts, Peeks, Closed;
        internal bool Match = true;
        internal bool PeerClosed;
        internal string Marker = "";
        internal readonly TaskCompletionSource Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public new async Task<IAdbShellSession> OpenShellAsync(string target, string command, bool redirectInput, CancellationToken token)
        {
            if (redirectInput)
            {
                Interlocked.Increment(ref Starts);
                Marker = Regex.Match(command, @"sonicroute-alias-[0-9a-f]{32}$").Value;
                if (Marker.Length == 0 || !command.Contains("get-current-user") || !command.Contains("read -r -t 4"))
                    throw new InvalidDataException("Unexpected challenge command.");
                Opened.TrySetResult(); await Release.Task.WaitAsync(token);
                return new PairShell("9876\nOK\n", () => Interlocked.Increment(ref Closed));
            }
            Interlocked.Increment(ref Peeks);
            if (PeerClosed) throw new InvalidOperationException("ADB stream closed.");
            if (command.Contains(Marker, StringComparison.Ordinal) || !command.Contains("/proc/9876/cmdline") ||
                !command.Contains("/proc/9876/comm") || !command.Contains("grep -Ex") || !command.Contains("get-current-user"))
                throw new InvalidDataException("The second transport must receive only the PID and fixed output filter.");
            return new PairShell((Match ? Marker : "sonicroute-alias-" + new string('0', 32)) + "\n", () => Interlocked.Increment(ref Closed));
        }
    }

    private static async Task WifiAliasPairChecksAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25)); var ct = deadline.Token;
        const string name = "adb-hw-key", service = "._adb-tls-connect._tcp";
        AndroidDevice Device(string serial, string target, int user = 0) =>
            new(serial + service, "Phone", "device", true, "hw", target)
            { AndroidUserId = user, ConnectionTarget = AdbTransportTarget.CreateSocket(target, "daemon-a"), IdentityFingerprint = new string('A', 64) };
        var a = Device(name, "7"); var b = Device(name + " (2)", "8"); var c = Device(name + " (3)", "9");
        var transport = new WifiProofTransport();
        await using var adb = new AdbClient(directory, transport);
        var store = new AndroidPhoneStore(Path.Combine(directory, "phones.json"));
        var manager = new AndroidConnectionManager(store, () => throw new InvalidOperationException("Unexpected discovery."));
        adb.AllowWifiAliasChallenge = manager.AllowsWifiAliasChallenge;
        await adb.VerifyWifiAliasesAsync([a], transport, ct);
        await adb.VerifyWifiAliasesAsync([a, b with { Serial = "192.0.2.1:38383" }], transport, ct);
        await adb.VerifyWifiAliasesAsync([a, b with { Serial = a.Serial }], transport, ct);
        await adb.VerifyWifiAliasesAsync([a, b with { ConnectionTarget = null }], transport, ct);
        await adb.VerifyWifiAliasesAsync([a, b with { AndroidUserId = 10 }], transport, ct);
        await adb.VerifyWifiAliasesAsync([a, b with { IdentityFingerprint = null }], transport, ct);
        await adb.VerifyWifiAliasesAsync([a, b with { HardwareId = null }], transport, ct);
        await adb.VerifyWifiAliasesAsync([a,b,c], transport, ct);
        Check(transport.Starts == 0, "single, weak, three-way, same serial, missing owner, unrelated user and non-mDNS observations launch no alias probes");
        AndroidDevice[] first = [a,b], concurrent = [b,a];
        Check(AndroidConnectionManager.IsAmbiguous(a, first), "a collision remains blocked until the exact attachment pair is proven");
        using var impatient = new CancellationTokenSource();
        var departed = adb.VerifyWifiAliasesAsync([a,b], transport, impatient.Token);
        await transport.Opened.Task.WaitAsync(ct);
        var pass = adb.VerifyWifiAliasesAsync(first, transport, ct);
        var otherScan = adb.VerifyWifiAliasesAsync(concurrent, transport, ct);
        impatient.Cancel();
        try { await departed; throw new Exception("Canceled demand completed."); } catch (OperationCanceledException) { }
        transport.Release.TrySetResult();
        await Task.WhenAll(pass, otherScan);
        foreach (var list in new[] { first, concurrent })
            Check(!AndroidConnectionManager.IsAmbiguous(list[0], list) && AndroidDeviceIdentity.Distinct(list).Count == 1,
                "both concurrent discovery orders accept the same proven pair after the first waiter canceled");
        AndroidDevice[] repeated = [b,a];
        await adb.VerifyWifiAliasesAsync(repeated, transport, ct);
        Check(transport.Starts == 1 && transport.Peeks == 1 && transport.Closed == 2,
            "repeated scans reuse one bounded lifetime challenge and dispose both shells");
        Check(!JsonSerializer.Serialize(first).Contains("WifiAliasProof") && !JsonSerializer.Serialize(first).Contains(transport.Marker),
            "the host never serializes process-local proof or nonce into device records");
        var observer = first[1] with { ConnectionTarget = AdbTransportTarget.CreateSocket("8", "daemon-b") };
        Check(AndroidConnectionManager.IsAmbiguous(first[0], [first[0],observer]), "a changed ADB daemon invalidates copied pair evidence");
        Check(AndroidConnectionManager.IsAmbiguous(first[0], [first[0],first[1],c]), "a proven pair cannot cover a third unproven device");
        AndroidDevice[] otherPair = [a,c];
        await adb.VerifyWifiAliasesAsync(otherPair, transport, ct);
        Check(AndroidConnectionManager.IsAmbiguous(first[1], [first[1],otherPair[1]]), "separate proofs with a common partner cannot be joined transitively");
        transport.Match = false;
        AndroidDevice[] wrong = [a, b with { TransportId="18", ConnectionTarget=AdbTransportTarget.CreateSocket("18","daemon-a") }];
        await adb.VerifyWifiAliasesAsync(wrong, transport, ct);
        await adb.VerifyWifiAliasesAsync(wrong, transport, ct);
        Check(transport.Starts == 3 && AndroidConnectionManager.IsAmbiguous(wrong[0], wrong),
            "an uncorrelated nonce on a replacement attachment fails closed without an immediate retry");
        transport.Match = true;
        await Task.Delay(TimeSpan.FromSeconds(12.1), ct);
        Check(transport.Starts == 3, "the failure backoff has no timer or autonomous probe");
        await adb.VerifyWifiAliasesAsync(wrong, transport, ct);
        Check(transport.Starts == 4 && !AndroidConnectionManager.IsAmbiguous(wrong[0], wrong), "a later existing discovery retries a transient failure");
        transport.PeerClosed = true;
        AndroidDevice[] interrupted = [a, Device("adb-hw-key (4)", "19"), Device("adb-other", "30") with { HardwareId = "other" }];
        await adb.VerifyWifiAliasesAsync(interrupted, transport, ct);
        Check(AndroidConnectionManager.IsAmbiguous(interrupted[0], interrupted) && !AndroidConnectionManager.IsAmbiguous(interrupted[2], interrupted),
            "an unexpectedly closed proof stream cannot discard or disable an unrelated device");
        store.RememberDevice(a);
        string id = store.Profile.Id;
        var disabled = new WifiProofTransport();
        await using var strict = new AdbClient(directory, disabled);
        strict.AllowWifiAliasChallenge = manager.AllowsWifiAliasChallenge;
        store.SetConnectionPolicy(id, AndroidConnectionPolicy.AppOnly);
        await strict.VerifyWifiAliasesAsync([a,b], disabled, ct);
        store.SetConnectionPolicy(id, AndroidConnectionPolicy.Automatic);
        store.SetDisconnected(a, true);
        await strict.VerifyWifiAliasesAsync([a,b], disabled, ct);
        store.SetDisconnected(a, false);
        store.SetAdbBindingRevoked(id, true);
        await strict.VerifyWifiAliasesAsync([a,b], disabled, ct);
        store.RemoveDevice(id);
        await strict.VerifyWifiAliasesAsync([a,b], disabled, ct);
        Check(disabled.Starts == 0, "App Only, manual disconnect, revoked ADB and removed profiles trigger no challenge during other phones' scans");
        Console.WriteLine($"PASS {_checks} ADB Wi-Fi alias fixture checks");
    }
}
