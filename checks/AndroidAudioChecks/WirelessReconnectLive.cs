using System.Diagnostics;
using System.Net;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    // Opt-in only. No profile writes, USB enumeration, shared daemon, pairing or helper installation.
    private static async Task CheckLiveWirelessReconnectAsync(string phoneFile, IPAddress savedHost)
    {
        var store = new AndroidPhoneStore(phoneFile);
        var profile = store.Profiles.Single(p => p is { ManuallyDisconnected: false, AdbBindingRevoked: false,
            ConnectionPolicy: not AndroidConnectionPolicy.AppOnly, LastDevice: { IsApp: false, IsWifi: true,
            HardwareId: not null, IdentityFingerprint: not null } }
            && p.LastWirelessAddress is { } address && IPEndPoint.TryParse(address, out var end) && end.Address.Equals(savedHost));
        var saved = profile.LastDevice!;
        using var keys = new AdbKeyStore();
        if (!File.Exists(keys.PrivateKeyPath) || !File.Exists(keys.PublicKeyPath)) throw new IOException("Existing ADB identity required.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = timeout.Token;
        string? endpoint = profile.LastWirelessAddress;
        for (int session = 0; session < 2; session++)
        {
            await using var transport = new DirectAdbTransport(keys, enumerateUsb: () => []);
            await using var adb = new AdbClient(".", transport);
            var discovery = new AdbTransportDiscovery(adb) { ReconnectFailure = Console.WriteLine };
            var clock = Stopwatch.StartNew();
            var result = await discovery.ReconnectAsync(saved, endpoint, token, automatic: session == 1);
            Check(result.Device.State == "device" && result.Device.ConnectionTarget != null &&
                AndroidDeviceIdentity.SamePhysicalDevice(saved, result.Device) &&
                result.Device.IdentityFingerprint == saved.IdentityFingerprint && (result.Device.AndroidUserId ?? 0) == (saved.AndroidUserId ?? 0),
                $"live session {session + 1} authenticated the expected phone and Android user in {clock.ElapsedMilliseconds} ms");
            endpoint = result.Device.Serial;
            Console.WriteLine($"endpoint changed since saved profile={endpoint != profile.LastWirelessAddress}");
            clock.Restart();
            var live = await discovery.ReconnectAsync(saved, profile.LastWirelessAddress, token);
            Check(AndroidDeviceIdentity.SameAttachment(result.Device, live.Device),
                $"live reconnect reused the existing transport in {clock.ElapsedMilliseconds} ms");
        }
    }
}
