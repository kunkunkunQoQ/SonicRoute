using System.Net.Sockets;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private sealed class MediaVolumeTransport : PairingFixtureTransport, IAdbTransport
    {
        internal int Reads, Writes, Index = 50;
        internal bool Refuse, LoseReply;
        public new async Task<AdbShellResult> RunShellAsync(string serial, string command, CancellationToken token)
        {
            if (!command.StartsWith("[ \"$(am get-current-user)\" = 0 ] && cmd media_session volume --stream 3 ", StringComparison.Ordinal))
                return new("", 1, "wrong user or stream");
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (command.Contains(" --set "))
            {
                Writes++;
                if (LoseReply) throw new SocketException();
                if (!Refuse) Index = int.Parse(command.Split(" --set ")[1].Split(' ')[0]);
            }
            else Reads++;
            return new($"[V] will control stream=3 (STREAM_MUSIC)\n[V] volume is {Index} in range [0..150]", 0);
        }
    }

    private static async Task AdbVolumeChecksAsync(string directory, AndroidPhoneStore store,
        AndroidDeviceDiscovery discovery, SrapPhoneTransport app, AndroidDevice device, CancellationToken ct)
    {
        var fixture = new MediaVolumeTransport();
        await using var client = new AdbClient(directory, fixture);
        var manager = new AndroidConnectionManager(store, () => discovery, app: app, adb: client);
        var operations = new SrapOperationAdapter(new AdbOperationAdapter(client), app, manager.IsCurrent, manager.OperationToken);
        var profile = store.Profile;
        var active = manager.Get(device);
        Check(manager.VolumeProbeTarget(active) == null && manager.ForFeature(device, PhoneFeature.Volume) == active.App && fixture.Reads == 0,
            "Automatic uses authenticated App media volume with zero ADB shell requests");
        manager.SetConnectionPolicy(profile.Id, AndroidConnectionPolicy.PreferAdb);
        Check(manager.VolumeProbeTarget(manager.Get(device)) == device && manager.ForFeature(device, PhoneFeature.Volume) == active.App,
            "Prefer ADB falls back to verified App before a real ADB volume reading");
        await Task.WhenAll(manager.ProbeVolumeAsync(device, ct), manager.ProbeVolumeAsync(device, ct));
        Check(fixture.Reads == 1 && fixture.Writes == 0 && manager.VolumeProbeTarget(manager.Get(device)) == null &&
            manager.ForFeature(device, PhoneFeature.Volume) == device && operations.CanControlVolume(device),
            "concurrent read-only probes share one result on the current attachment");
        Check(await operations.VolumeAsync(device, 43, ct) == 43 && fixture.Index == 65 && fixture.Writes == 1,
            "one absolute write converts percent to native volume and verifies its readback");
        fixture.Refuse = true;
        try { await operations.VolumeAsync(device, 80, ct); throw new InvalidOperationException("unapplied volume reported successful"); }
        catch (SrapException error) when (error.Code == "unavailable") { }
        Check(fixture.Writes == 2 && !operations.CanAdjustVolume(device) && operations.CanControlVolume(device) &&
            await operations.VolumeAsync(device, null, ct) == 43, "OEM rejected volume changes preserve independent read access and exact state");
        manager.SetConnectionPolicy(profile.Id, AndroidConnectionPolicy.Automatic);
        Check(manager.ForFeature(device, PhoneFeature.Volume) == active.App && manager.VolumeProbeTarget(manager.Get(device)) == null,
            "Automatic retains the cheaper authenticated App path after ADB verification");
        var isolated = device with { AndroidUserId = 10 };
        try { await client.MediaVolume.RunAsync(client, isolated, null, true, default, ct); throw new InvalidOperationException("scope mismatch accepted"); }
        catch (SrapException) { }
        Check(!client.MediaVolume.Readable(isolated, default) && fixture.Writes == 2, "a different Android user gets no cached ADB volume");
        fixture.Refuse = false;
        fixture.LoseReply = true;
        var replacement = device with { ConnectionTarget = "new-target" };
        try { await client.MediaVolume.RunAsync(client, replacement, 70, false, default, ct); throw new InvalidOperationException("lost response reported success"); }
        catch (SocketException) { }
        Check(fixture.Writes == 3, "socket failure after a write never resends it");
        Check(AdbMediaVolume.Parse("[V] volume is 5 in range [0..15]") == null &&
            AdbMediaVolume.Parse("[V] will control stream=3 (STREAM_MUSIC)\n[V] volume is 200 in range [0..15]") == null,
            "unscoped and invalid native media-volume responses are rejected");
    }
}
