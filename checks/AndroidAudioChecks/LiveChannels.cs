using System.Diagnostics;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    // Use the existing authenticated Windows identity, but write only to a temporary copy
    // of its device library. No pairing, revocation, audio or input is initiated here.
    private static async Task LiveChannelsAsync(string runtimeDirectory, string trustedDirectory, int soakSeconds = 0, bool media = false, bool monitorNetwork = false, bool adbFallback = false, System.Net.IPEndPoint? endpoint = null, bool adbVolumeOnly = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(soakSeconds));
        var ct = timeout.Token;
        var scratch = Directory.CreateTempSubdirectory("SonicRouteChannelChecks");
        try
        {
            var storePath = Path.Combine(scratch.FullName, "android-phone.json");
            File.Copy(Path.Combine(trustedDirectory, "android-phone.json"), storePath);
            var store = new AndroidPhoneStore(storePath);
            await using var adb = new AdbClient(runtimeDirectory);
            var discovery = new AndroidDeviceDiscovery(t => adb.DevicesAsync(t, deduplicate: false));
            await using var app = new SrapPhoneTransport(store, trustedDirectory);
            var connections = new AndroidConnectionManager(store, () => discovery, app: app, adb: adb);
            var operations = new SrapOperationAdapter(new AdbOperationAdapter(adb), app, connections.IsCurrent, connections.OperationToken);
            var raw = await discovery.ReadAsync(ct);
            var profile = store.Profiles.Single(p => p.LastDevice is { IsApp: false } && p.AppPublicKeySha256 != null
                && raw.Any(d => d.State == "device" && store.FindProfile(d)?.Id == p.Id));
            if (endpoint != null)
            {
                store.RememberAppAddress(profile.Id, profile.AppPublicKeySha256!, endpoint);
                profile = store.Profiles.Single(p => p.Id == profile.Id);
                Console.WriteLine("Using the supplied endpoint hint in the temporary library; the stored certificate pin is required");
            }
            var logical = profile.LastDevice!;
            if (adbVolumeOnly)
            {
                connections.SetConnectionPolicy(profile.Id, AndroidConnectionPolicy.AdbOnly);
                var channels = connections.Get(logical);
                var target = connections.VolumeProbeTarget(channels) ?? throw new IOException("No fresh ADB attachment");
                var timer = Stopwatch.StartNew();
                await connections.ProbeVolumeAsync(target, ct);
                Console.WriteLine($"First on-demand ADB media-volume probe {timer.Elapsed.TotalMilliseconds:F1} ms");
                Check(channels.App == null && connections.ForFeature(logical, PhoneFeature.Volume) == target, "ADB Only resolves verified volume with no SRAP connection");
                timer.Restart();
                Check(connections.VolumeProbeTarget(channels) == null, "a second capabilities opening uses the cached ADB probe");
                Console.WriteLine($"Cached ADB capability selection {timer.Elapsed.TotalMilliseconds:F2} ms");
                timer.Restart();
                int level = await operations.VolumeAsync(target, null, ct);
                Check(level is >= 0 and <= 100, $"System media volume read back at {level}%, user {target.AndroidUserId} in {timer.Elapsed.TotalMilliseconds:F1} ms");
                return;
            }
            if (adbFallback)
            {
                store.SetConnectionPolicy(profile.Id, AndroidConnectionPolicy.Automatic);
                try { await app.ReconnectAsync(store.Profiles.Single(p => p.Id == profile.Id), ct); }
                catch (SrapException error) when (error.Code == "unavailable")
                { Console.WriteLine("App unreachable through the current network"); }
                var state = connections.Get(logical);
                Console.WriteLine($"ACTIVE adb={state.Adb != null} app={state.App != null}");
                Check(state.Profile?.Id == profile.Id && state.Adb != null && state.State == AndroidManagedConnectionState.Connected,
                    "Automatic keeps the original logical phone online over ADB");
                var catalog = connections.ForFeature(logical, PhoneFeature.Catalog);
                Check(catalog is { IsApp: false } && (await operations.AppsAsync(catalog, ct, ["org.sonicroute.app"])).Count == 1,
                    "Automatic reads the authenticated phone catalog over the surviving ADB channel");
                var device = connections.ForFeature(logical, PhoneFeature.Files);
                Check(device is { IsApp: false } && (await operations.OpenFiles(device).ListAsync(operations.FileRoot(device)!, ct)) != null,
                    "Automatic completes a read-only directory operation");
                if (connections.VolumeProbeTarget(state) is { } probe) await connections.ProbeVolumeAsync(probe, ct);
                var volumeRoute = connections.ForFeature(logical, PhoneFeature.Volume);
                Check(volumeRoute != null && (state.App != null || !volumeRoute.IsApp) &&
                    await operations.VolumeAsync(volumeRoute, null, ct) is >= 0 and <= 100,
                    $"Automatic reads actual system media volume via {(volumeRoute?.IsApp == true ? "App" : "ADB")}");
                return;
            }
            if (monitorNetwork)
            {
                foreach (var other in store.Profiles.Where(p => p.Id != profile.Id && p.LastDevice != null))
                    store.SetDisconnected(other.LastDevice!, true);
                store.SetConnectionPolicy(profile.Id, AndroidConnectionPolicy.Automatic);
                app.Start();
                AndroidDevice? first = null;
                var watch = Stopwatch.StartNew();
                bool wasOnline = false;
                int confirmedReads = 0;
                double lastReadAt = -10;
                Console.WriteLine($"INITIAL adb={connections.Get(logical).Adb != null} app={connections.Get(logical).App != null}");
                while (watch.Elapsed < TimeSpan.FromSeconds(150))
                {
                    var state = connections.Get(logical);
                    if (state.App != null)
                    {
                        try
                        {
                            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            read.CancelAfter(TimeSpan.FromSeconds(4));
                            int level = await operations.VolumeAsync(state.App, null, read.Token);
                            if (level is < 0 or > 100) throw new InvalidDataException("Unexpected media volume");
                            confirmedReads++;
                            lastReadAt = watch.Elapsed.TotalSeconds;
                            if (!wasOnline) Console.WriteLine($"APP_ONLINE elapsed={watch.Elapsed.TotalSeconds:F1} adb={state.Adb != null}");
                            if (first != null && !ReferenceEquals(first, state.App))
                            {
                                Check(state.Profile?.Id == profile.Id && state.Adb != null && !connections.IsCurrent(first),
                                    $"automatic mTLS recovery after network change, original profile restored at {watch.Elapsed.TotalSeconds:F1}s");
                                return;
                            }
                            first ??= state.App;
                            wasOnline = true;
                        }
                        catch (Exception error) when (error is IOException or OperationCanceledException)
                        { Console.WriteLine($"READ_INTERRUPTED elapsed={watch.Elapsed.TotalSeconds:F1} type={error.GetType().Name}"); }
                    }
                    else if (wasOnline)
                    {
                        Console.WriteLine($"APP_OFFLINE elapsed={watch.Elapsed.TotalSeconds:F1} adb={state.Adb != null}");
                        if (state.Adb != null)
                            Check((await adb.AppsAsync(state.Adb, ct, ["org.sonicroute.app"])).Count == 1, "ADB remains usable across real App interruption");
                        wasOnline = false;
                    }
                    await Task.Delay(1000, ct);
                }
                Check(wasOnline && first != null && watch.Elapsed.TotalSeconds - lastReadAt < 5,
                    "real App channel confirmed by a recent read at the end of observation");
                Console.WriteLine($"No replacement authenticated attachment observed; successful reads={confirmedReads}");
                return;
            }
            var aliases = raw.Where(d => connections.IsCurrent(d) && store.FindProfile(d)?.Id == profile.Id).ToArray();
            foreach (var alias in aliases)
            {
                var list = await adb.AppsAsync(alias, ct, ["org.sonicroute.app"]);
                Check(list.Any(a => a.Package == "org.sonicroute.app" && a.Uid > 0),
                    $"authorized {(alias.IsWifi ? "Wi-Fi" : "USB")} attachment queried installed app in user {alias.AndroidUserId}");
            }
            Check(aliases.Length > 0, "at least one verified ADB attachment");
            foreach (var mode in new[] { AndroidConnectionPolicy.AdbOnly, AndroidConnectionPolicy.Automatic,
                AndroidConnectionPolicy.PreferApp, AndroidConnectionPolicy.AppOnly, AndroidConnectionPolicy.PreferAdb })
            {
                connections.SetConnectionPolicy(profile.Id, mode);
                var current = store.Profiles.Single(p => p.Id == profile.Id);
                if (mode != AndroidConnectionPolicy.AdbOnly && app.Resolve(current) == null)
                    await app.ReconnectAsync(current, ct);
                var channels = connections.Get(logical);
                Check(channels.Profile?.Id == profile.Id && channels.Device != null, $"{mode} preserves the online logical device");
                Check((channels.App != null) == (mode != AndroidConnectionPolicy.AdbOnly) &&
                    (channels.Adb != null) == (mode != AndroidConnectionPolicy.AppOnly), $"{mode} admits exactly the allowed live channels");
                var watch = Stopwatch.StartNew();
                var catalog = connections.ForFeature(logical, PhoneFeature.Catalog) ?? throw new InvalidOperationException("No catalog");
                var rows = await operations.AppsAsync(catalog, ct, ["org.sonicroute.app"]);
                Check(rows.Count == 1, $"{mode} catalog via {(catalog.IsApp ? "App" : "ADB")} returned app in {watch.ElapsedMilliseconds} ms");
                var files = connections.ForFeature(logical, PhoneFeature.Files);
                Check((files != null) == (mode != AndroidConnectionPolicy.AppOnly), $"{mode} respects ADB file access");
                if (connections.VolumeProbeTarget(channels) is { } probe) await connections.ProbeVolumeAsync(probe, ct);
                var volume = connections.ForFeature(logical, PhoneFeature.Volume);
                Check(volume != null && volume.IsApp == (mode is not (AndroidConnectionPolicy.AdbOnly or AndroidConnectionPolicy.PreferAdb)) &&
                    await operations.VolumeAsync(volume, null, ct) is >= 0 and <= 100, $"{mode} reads actual media volume via {(volume?.IsApp == true ? "App" : "ADB")}");
                Check(current.RetainedApps.SequenceEqual(profile.RetainedApps), $"{mode} preserves pinned apps");
                if (mode == AndroidConnectionPolicy.Automatic && files != null && volume != null)
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, connections.OperationToken(files));
                    var ls = operations.OpenFiles(files).ListAsync(operations.FileRoot(files)!, read.Token);
                    var vol = operations.VolumeAsync(volume, null, ct);
                    await Task.WhenAll(ls, vol);
                    Check(vol.Result is >= 0 and <= 100, "concurrent ADB file listing and SRAP volume read completed");
                }
                if (channels.App != null)
                    Console.WriteLine($"app announced user scope={app.Session(channels.App)!.Capabilities.Entries.GetValueOrDefault("identity.alias.adb")?.Limits?.ContainsKey("appUid")} " +
                        $"capture granted={operations.AppCapture(channels.App)?.LocalSourceKey != null}");
            }
            if (media)
                await CheckLiveMediaChannelsAsync(adb, connections, profile, ct);
            if (soakSeconds > 0 && connections.Get(logical).App is { } attached && app.Session(attached) is { } session)
            {
                try { await SrapVerifySoakAsync(session, soakSeconds, ct); }
                catch (OperationCanceledException) when (session.Token.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    Console.WriteLine("SOAK interrupted. Session end reason: " + (await session.Completion ?? "transport_closed"));
                    var remaining = connections.Get(logical);
                    Check(remaining.Adb != null && remaining.Profile?.Id == profile.Id, "ADB serves the same profile after an interrupted SRAP session");
                    var recovered = await app.ReconnectAsync(profile, ct);
                    Check(await operations.VolumeAsync(recovered, null, ct) is >= 0 and <= 100, "reauthenticated App reads volume after disruption");
                    throw;
                }
            }
            await store.FlushAsync();
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task CheckLiveMediaChannelsAsync(AdbClient adb, AndroidConnectionManager manager, AndroidPhoneProfile profile, CancellationToken token)
    {
        var selected = manager.Get(profile.LastDevice).Adb ?? throw new InvalidOperationException("ADB required");
        using var run = CancellationTokenSource.CreateLinkedTokenSource(token, manager.OperationToken(selected));
        await using var displays = new AndroidVirtualDisplayManager(() => new InProcessVirtualDisplayClient(adb));
        var timer = Stopwatch.StartNew();
        var display = await displays.OpenAsync(selected, AndroidApp.DeviceAudio, 40, 40, run.Token);
        var handle = display.WindowHandle;
        Check(handle != 0 && display.State == VirtualDisplayState.Active, $"ADB mirror presented in {timer.ElapsedMilliseconds} ms");
        await using var capture = new AndroidAudioSession(adb);
        capture.SetMute(true);
        await capture.StartAsync(selected, AndroidApp.DeviceAudio, keepPhoneAudio: true, run.Token);
        long before = capture.PacketsDecoded;
        manager.SetConnectionPolicy(profile.Id, AndroidConnectionPolicy.PreferApp);
        await Task.Delay(1500, token);
        Check(display.State == VirtualDisplayState.Active && display.WindowHandle == handle &&
            capture.State.State == CaptureState.Receiving && capture.PacketsDecoded > before, "live ADB mirror and capture continue when App becomes preferred");
        before = capture.PacketsDecoded;
        manager.SetConnectionPolicy(profile.Id, AndroidConnectionPolicy.AdbOnly);
        await Task.Delay(1500, token);
        Check(manager.Get(profile.LastDevice).App == null && display.WindowHandle == handle && capture.PacketsDecoded > before,
            "closing real App transport leaves ADB video handle and advancing audio packets intact");
        await capture.StopAsync();
        await displays.CloseDeviceAsync(selected);
        Check(display.WindowHandle == 0 && capture.State.State == CaptureState.Idle, "capture and mirror stopped and released");
    }
}
