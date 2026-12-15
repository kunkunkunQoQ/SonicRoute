using System.Text.Json;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static async Task PhoneLibraryAsync(string[] args)
    {
        // A unique fixture root is intentionally retained; this check never cleans or reuses user files.
        string directory = Path.Combine(args.Length > 1 ? Path.GetDirectoryName(Path.GetFullPath(args[1]))! : AppContext.BaseDirectory,
            "phone-library-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await CheckAppSmartVolumeMigrationAsync(directory);
        string legacyPath = Path.Combine(directory, "legacy.json");
        var legacyDevice = new AndroidDevice("legacy-usb", "Legacy phone", "device", false);
        var legacyApp = new AndroidApp("cn.test.shared", "Legacy name", 101, "media");
        await File.WriteAllTextAsync(legacyPath, JsonSerializer.Serialize(new
        {
            Version = 1, Name = "Legacy", Device = legacyDevice, Apps = new[] { legacyApp }, HiddenPackages = Array.Empty<string>()
        }));
        var legacy = new AndroidPhoneStore(legacyPath);
        Check(legacy.Profile.RetainedApps.Count == 1 && legacy.Profile.QuickPanelApps.Count == 1
            && legacy.Profile.QuickPanelApps[0].Package == legacyApp.Package
            && legacy.IsSmartVolumeEnabled(legacyDevice, legacyApp.Package),
            "v1 phone library migration defaults every retained app to visible and SmartVolume enabled");

        int legacyChanges = 0; legacy.Changed += () => ++legacyChanges;
        legacy.SetSmartVolume(legacyApp.Package, false);
        Check(legacy.Profile.DisabledSmartVolumeApps.SequenceEqual(new[] { legacyApp.Package })
            && !legacy.IsSmartVolumeEnabled(legacyDevice, legacyApp.Package)
            && legacy.Profile.QuickPanelApps.Count == 1, "SmartVolume toggle updates the app's SmartVolume setting while keeping pinned apps in QuickPanelApps");
        await legacy.FlushAsync();
        var hiddenReload = new AndroidPhoneStore(legacyPath);
        Check(hiddenReload.Profile.DisabledSmartVolumeApps.SequenceEqual(new[] { legacyApp.Package })
            && !hiddenReload.IsSmartVolumeEnabled(legacyDevice, legacyApp.Package)
            && hiddenReload.Profile.QuickPanelApps.Count == 1, "disabled SmartVolume state persists across reload");
        int afterHide = legacyChanges;
        legacy.SetSmartVolume(legacyApp.Package, false);
        Check(legacyChanges == afterHide, "repeating an unchanged SmartVolume request is a no-op");
        legacy.SetSmartVolume(legacyApp.Package, true);
        Check(legacy.Profile.DisabledSmartVolumeApps.Count == 0 && legacy.IsSmartVolumeEnabled(legacyDevice, legacyApp.Package)
            && ReferenceEquals(legacy.Profile.QuickPanelApps, legacy.Profile.RetainedApps),
            "QuickPanelApps always reuses the retained-app list and SmartVolume restores to default on");
        legacy.SetSmartVolume(legacyApp.Package, false);
        legacy.Remove(legacyApp.Package);
        await legacy.FlushAsync();
        var legacyReload = new AndroidPhoneStore(legacyPath);
        Check(legacyReload.Profile.RetainedApps.Count == 0 && legacyReload.Profile.QuickPanelApps.Count == 0
            && legacyReload.Profile.DisabledSmartVolumeApps.Count == 0,
            "unpinning clears retained, quick-panel and SmartVolume state and persists across reload");

        string file = Path.Combine(directory, "multi.json");
        var store = new AndroidPhoneStore(file);
        var phoneAUsb = new AndroidDevice("usb-A", "A USB", "device", false, "hw-A", "1");
        var phoneAWifi = new AndroidDevice("192.0.2.10:4000", "A mDNS", "device", true, "hw-A", "2");
        var phoneAIp = new AndroidDevice("192.0.2.10:5555", "A IP", "device", true, "hw-A", "3");
        var phoneB = new AndroidDevice("usb-B", "B USB", "device", false, "hw-B", "4");
        var appA = new AndroidApp("cn.test.shared", "App on A", 201, "media");
        var appB = new AndroidApp("cn.test.shared", "App on B", 302, "video");

        store.RememberDevice(phoneAUsb);
        store.Retain(appA);
        store.SetSmartVolume(appA.Package, false);
        store.RememberDevice(phoneB);
        store.Retain(appB);
        Check(store.Profiles.Count == 2 && store.Profile.LastDevice == phoneB,
            "explicitly remembering a second phone creates and selects a separate library");
        Check(store.Profiles.Single(p => p.LastDevice?.HardwareId == "hw-A").RetainedApps.Single().Name == appA.Name
            && !store.IsSmartVolumeEnabled(phoneAUsb, appA.Package)
            && store.IsSmartVolumeEnabled(phoneB, appB.Package)
            && store.Profile.RetainedApps.Single().Uid == appB.Uid && store.Profile.QuickPanelApps.Count == 1,
            "same package keeps independent names, UIDs and SmartVolume state across phones");

        store.ObserveDevices(new[] { phoneAUsb with { Name = "A scanned" }, phoneB with { Name = "B scanned" } });
        Check(store.Profile.LastDevice?.HardwareId == "hw-B" && store.Profile.RetainedApps.Single().Name == appB.Name,
            "device discovery updates device records without changing selection or app metadata");
        store.RememberDevice(phoneAWifi);
        Check(store.Profiles.Count == 2 && store.Profile.LastDevice == phoneAWifi,
            "USB and mDNS transports with the same hardware identity merge into one selected profile");
        store.RememberDevice(phoneAIp);
        Check(store.Profiles.Count == 2 && store.Profile.LastDevice == phoneAIp,
            "USB and IP transports with the same hardware identity continue to merge");
        string phoneBId = store.Profiles.Single(p => p.LastDevice?.HardwareId == "hw-B").Id;
        Check(store.FindProfile(phoneAWifi)?.Id == store.Profile.Id && !store.SelectProfile("missing-profile")
            && store.SelectProfile(phoneBId) && store.Profile.Id == phoneBId,
            "identity lookup resolves alternate transports and profile switching rejects unknown IDs");

        store.UpdateMetadata(phoneAUsb, new[] { appA with { Name = "A refreshed", Uid = 211 } });
        Check(store.Profiles.Single(p => p.LastDevice?.HardwareId == "hw-A").RetainedApps.Single().Name == "A refreshed"
            && store.Profile.Id == phoneBId,
            "delayed metadata refresh targets its device profile without switching the user's selection");
        store.SelectProfile(store.Profiles.Single(p => p.LastDevice?.HardwareId == "hw-B").Id);
        store.ObserveDevices(new[] { phoneAWifi, phoneB });
        Check(store.Profile.LastDevice?.HardwareId == "hw-B" && store.Profile.RetainedApps.Single().Name == appB.Name,
            "switching libraries and scanning another phone never overwrites the selected library contents");

        int changes = 0; store.Changed += () => ++changes;
        var selectedList = store.Profile.QuickPanelApps;
        store.SetSmartVolume(appB.Package, true);
        store.Retain(appB);
        store.UpdateMetadata(phoneB, new[] { appB });
        Check(changes == 0 && ReferenceEquals(selectedList, store.Profile.QuickPanelApps),
            "unchanged SmartVolume, retain and metadata events emit no change and preserve list references");
        store.Rename("Phone B");
        await store.FlushAsync();
        var restored = new AndroidPhoneStore(file);
        Check(restored.Profiles.Count == 2 && restored.Profile.Name == "Phone B"
            && restored.Profile.RetainedApps.Single().Name == appB.Name
            && restored.Profiles.Single(p => p.LastDevice?.HardwareId == "hw-A").RetainedApps.Single().Name == "A refreshed",
            "reload restores selected library and both independent retained-app lists");

        string legacyIpPath = Path.Combine(directory, "legacy-ip.json");
        var legacyIp = new AndroidDevice("192.0.2.11:5555", "Saved IP", "device", true);
        var legacyIpApp = new AndroidApp("cn.test.legacyip", "Saved IP app", 611, "media");
        await File.WriteAllTextAsync(legacyIpPath, JsonSerializer.Serialize(new
        {
            Version = 1, Name = "Saved IP phone", Device = legacyIp, Apps = new[] { legacyIpApp }, HiddenPackages = Array.Empty<string>()
        }));
        var legacyIpStore = new AndroidPhoneStore(legacyIpPath);
        var legacyMdns = new AndroidDevice("adb-hw-ip._adb-tls-connect._tcp", "mDNS", "device", true, "hw-legacy-ip");
        var identifiedIp = legacyIp with { HardwareId = "hw-legacy-ip", Name = "IP transport" };
        legacyIpStore.ObserveDevices(new[] { legacyMdns, identifiedIp });
        Check(legacyIpStore.Profiles.Count == 2 && legacyIpStore.Profile.Name == "Saved IP phone"
            && legacyIpStore.FindProfile(identifiedIp)?.RetainedApps.Count == 0
            && legacyIpStore.Profile.RetainedApps.Single() == legacyIpApp,
            "old IP-only settings are preserved separately until the user explicitly associates a verified attachment");

        var mergeStore = new AndroidPhoneStore(Path.Combine(directory, "stale-endpoint-profiles.json"));
        var mergeUsb = new AndroidDevice("usb-merge", "USB phone", "device", false, "hw-merge", "11");
        var mergeIp = new AndroidDevice("192.0.2.12:5555", "Old IP", "device", true);
        var usbSavedApp = new AndroidApp("cn.test.usbmember", "USB member", 701, "media");
        var ipSavedApp = new AndroidApp("cn.test.ipmember", "IP member", 702, "other");
        mergeStore.RememberDevice(mergeUsb);
        mergeStore.Rename("Saved USB name");
        mergeStore.Retain(usbSavedApp);
        mergeStore.SetSmartVolume(usbSavedApp.Package, false);
        mergeStore.RememberDevice(mergeIp);
        mergeStore.Rename("Saved IP name");
        mergeStore.Retain(ipSavedApp);
        mergeStore.SetSmartVolume(ipSavedApp.Package, false);
        string selectedIpId = mergeStore.Profile.Id;
        var identifiedMergeIp = mergeIp with { HardwareId = "hw-merge", Name = "IP resolved" };
        var mergeMdns = new AndroidDevice("adb-merge._adb-tls-connect._tcp", "mDNS resolved", "device", true, "hw-merge");
        mergeStore.ObserveDevices(new[] { mergeMdns, identifiedMergeIp });
        Check(mergeStore.Profiles.Count == 2 && mergeStore.Profile.RetainedApps.Single() == ipSavedApp
            && mergeStore.FindProfile(identifiedMergeIp)?.RetainedApps.Single() == usbSavedApp,
            "a returning IP cannot merge a saved USB library and an old endpoint library");
        Check(mergeStore.BindExplicit(identifiedMergeIp, selectedIpId, mergeStore.ManagementRevision)
            && mergeStore.Profiles.Count == 1 && mergeStore.Profile.Id == selectedIpId
            && mergeStore.Profile.Name == "Saved IP name" && mergeStore.SelectProfile(selectedIpId)
            && mergeStore.Profile.RetainedApps.Select(a => a.Package).ToHashSet(StringComparer.Ordinal)
                .SetEquals(new[] { usbSavedApp.Package, ipSavedApp.Package })
            && mergeStore.Profile.DisabledSmartVolumeApps.ToHashSet(StringComparer.Ordinal)
                .SetEquals(new[] { usbSavedApp.Package, ipSavedApp.Package })
            && mergeStore.Profile.QuickPanelApps.Count == 2,
            "explicit selection merges the verified phone while preserving membership and Smart Volume settings");

        string settingsPath = Path.Combine(directory, "audio-settings.json");
        await File.WriteAllTextAsync(settingsPath, JsonSerializer.Serialize(new
        {
            Version = 1,
            Apps = new Dictionary<string, AndroidAppAudioSettings>
            {
                [appA.Package] = new(37, "legacy-output")
            }
        }));
        var settings = new AndroidAudioSettingsStore(settingsPath);
        Check(settings.Get(appA.Package) is { Volume: 37, OutputId: "legacy-output" }
            && settings.Get(phoneAUsb, appA.Package) is { Volume: 37, OutputId: "legacy-output" },
            "legacy v1 app volume remains readable through generic and device-aware lookup");
        settings.Remember(phoneAUsb, appA.Package, 41, "output-A");
        settings.Remember(phoneB, appB.Package, 73, "output-B");
        await settings.FlushAsync();
        var settingsReload = new AndroidAudioSettingsStore(settingsPath);
        Check(settingsReload.Get(phoneAUsb, appA.Package) is { Volume: 41, OutputId: "output-A" }
            && settingsReload.Get(phoneAWifi, appA.Package) is { Volume: 41, OutputId: "output-A" }
            && settingsReload.Get(phoneB, appB.Package) is { Volume: 73, OutputId: "output-B" }
            && settingsReload.Get(appA.Package).Volume == 37,
            "same-package audio settings persist independently per phone while preserving the legacy fallback");

        string catalogPath = Path.Combine(directory, "catalog.json");
        var catalogFetches = new Dictionary<string, int>(StringComparer.Ordinal);
        var catalog = new AndroidAppCatalogCache(catalogPath, (device, token) =>
        {
            token.ThrowIfCancellationRequested();
            string key = AndroidDeviceIdentity.Key(device);
            catalogFetches[key] = catalogFetches.GetValueOrDefault(key) + 1;
            var app = new AndroidApp(appA.Package, key == "device:hw-A" ? "Catalog A" : "Catalog B",
                key == "device:hw-A" ? 401 : 502, "media");
            return Task.FromResult<IReadOnlyList<AndroidApp>>(new[] { app });
        });
        var catalogA = await catalog.GetAsync(phoneAUsb, false, default);
        var catalogB = await catalog.GetAsync(phoneB, false, default);
        var catalogAAlternateTransport = await catalog.GetAsync(phoneAWifi, false, default);
        Check(catalogFetches.Count == 2 && catalogFetches.GetValueOrDefault("device:hw-A") == 1
            && catalogFetches.GetValueOrDefault("device:hw-B") == 1
            && catalogAAlternateTransport.Single().Name == catalogA.Single().Name
            && catalogB.Single().Name == "Catalog B",
            "on-demand catalogues fetch once per phone, switch independently, and share snapshots across transports");
        int unexpectedFetches = 0;
        var catalogReload = new AndroidAppCatalogCache(catalogPath, (device, token) =>
        {
            ++unexpectedFetches;
            return Task.FromResult<IReadOnlyList<AndroidApp>>(Array.Empty<AndroidApp>());
        });
        var diskA = await catalogReload.GetAsync(phoneAWifi, false, default);
        var diskB = await catalogReload.GetAsync(phoneB, false, default);
        var diskAUsb = await catalogReload.GetAsync(phoneAUsb, false, default);
        Check(unexpectedFetches == 0 && diskA.Single().Name == "Catalog A" && diskB.Single().Name == "Catalog B"
            && diskAUsb.Single().Name == "Catalog A",
            "restart reloads each phone's own disk catalogue and alternate transports hit the same saved identity");

        string scopePath = Path.Combine(directory, "scope.json");
        var scopes = new AndroidPhoneStore(scopePath);
        var primaryUser = phoneAUsb with { AndroidUserId = 0 };
        var secondaryUser = phoneAUsb with { AndroidUserId = 10 };
        scopes.RememberDevice(primaryUser);
        string ownerProfile = scopes.Profile.Id;
        scopes.Retain(appA);
        scopes.RememberDevice(secondaryUser);
        Check(scopes.Profile.RetainedApps.Count == 0 && scopes.Profile.Id != ownerProfile
            && AndroidDeviceIdentity.Key(primaryUser) != AndroidDeviceIdentity.Key(secondaryUser),
            "Android users on the same hardware cannot inherit each other's pinned app or preference key");
        scopes.SelectProfile(ownerProfile);
        scopes.SetConnectionPolicy(ownerProfile, AndroidConnectionPolicy.AppOnly);
        scopes.SetAdbBindingRevoked(ownerProfile, true);
        var restricted = new AndroidPhoneStore(scopePath);
        restricted.ObserveDevices([primaryUser]);
        Check(restricted.Profile.AdbBindingRevoked && restricted.Profile.ConnectionPolicy == AndroidConnectionPolicy.AppOnly
            && !restricted.BindExplicit(primaryUser, ownerProfile, restricted.ManagementRevision),
            "policy and ADB revocation survive reload, observation and a stale add");
        string pin = new('A', 64);
        string appId = scopes.RegisterApp(pin, new(System.Net.IPAddress.Loopback, 1234), scopes.ManagementRevision).Id;
        scopes.SetConnectionPolicy(ownerProfile, AndroidConnectionPolicy.Automatic);
        var restoredAdb = primaryUser with { ConnectionTarget = "fixture", IdentityFingerprint = new string('1', 64) };
        Check(scopes.BindExplicit(restoredAdb, ownerProfile, scopes.ManagementRevision, restoreAdbBinding: true)
            && !scopes.Profile.AdbBindingRevoked, "explicit recovery on the authorized identified attachment restores the ADB channel");
        scopes.MergeVerifiedAppAlias(ownerProfile, appId, pin, scopes.LibraryRevision, true, () => { }, null);
        scopes.SetConnectionPolicy(ownerProfile, AndroidConnectionPolicy.AppOnly);
        var detachedApp = scopes.DetachAppAlias(ownerProfile, pin);
        Check(detachedApp != null && detachedApp.Id != ownerProfile && detachedApp.LastDevice?.IsApp == true
            && detachedApp.AppPublicKeySha256 == pin && !detachedApp.AppTrustRevoked
            && scopes.FindProfile(primaryUser)?.AppPublicKeySha256 == null
            && scopes.FindProfile(primaryUser)?.ConnectionPolicy == AndroidConnectionPolicy.Automatic
            && scopes.FindProfile(primaryUser)!.RetainedApps.Single() == appA,
            "detaching an App alias separates ADB and App into independent profiles without revoking App trust");
        scopes.MergeVerifiedAppAlias(ownerProfile, detachedApp!.Id, pin, scopes.LibraryRevision, true, () => { }, null);
        scopes.RevokeAppTrust(ownerProfile, pin);
        var repaired = scopes.RegisterApp(pin, new(System.Net.IPAddress.Loopback, 4321), scopes.ManagementRevision);
        Check(repaired.Id != ownerProfile && repaired.LastDevice!.IsApp
            && scopes.FindProfile(primaryUser)?.AppPublicKeySha256 == null && scopes.FindProfile(primaryUser)!.RetainedApps.Single() == appA,
            "fresh App pairing cannot revive a revoked dual-channel alias or inherit its pinned apps");

        var labels = new AndroidAppCatalogCache(Path.Combine(directory, "catalog-scopes.json"),
            (phone, _) => Task.FromResult<IReadOnlyList<AndroidApp>>([appA with { Name = phone.IsApp ? "Launcher" : "ADB catalog" }]));
        var launcher = new AndroidDevice(pin, "Phone", "device", true) { IsApp = true, BoundAdbKey = AndroidDeviceIdentity.Key(primaryUser) };
        await labels.GetAsync(primaryUser, false, default);
        Check(!labels.TryGet(launcher, out _) && labels.TryFindCachedName(appA.Package, [secondaryUser]) == null,
            "a linked App or secondary Android user cannot read a cached ADB catalogue or label");
        await labels.GetAsync(launcher, false, default);
        Check(labels.TryFindCachedName(appA.Package, [launcher]) == "Launcher" && labels.TryFindCachedName(appA.Package, [primaryUser]) == "ADB catalog",
            "catalogue labels are selected by scope even when the phone key and package match");

        var externalSettings = new AndroidAudioSettingsStore(Path.Combine(directory, "app-only-routing.json"));
        var appOnly = launcher with { BoundAdbKey = null };
        Check(settingsReload.Get(secondaryUser, appA.Package).Volume == 100 && settingsReload.Get(appOnly, appA.Package).Volume == 100,
            "unscoped v1 primary-user ADB defaults never flow into another user or App-only peer");
        string oldExternal = ExternalAudioPreference.AndroidKey(appOnly, appA.Package)!;
        string logicalExternal = ExternalAudioPreference.AndroidKey(launcher, appA.Package)!;
        string oldSink = AndroidOutputIdentity.FormatDeviceId(AndroidDeviceIdentity.Key(appOnly), "speaker");
        externalSettings.RememberExternalAudio(new(oldExternal, "App", appA, 37, true, [oldSink], true, false));
        await externalSettings.FlushAsync();
        externalSettings = new AndroidAudioSettingsStore(externalSettings.FilePath);
        Check(externalSettings.FindExternalAudio(oldExternal) is { Volume: 37, Muted: true, Resume: false },
            "App-only saved card and routing preferences reload with the pinned peer key");
        var undoExternal = externalSettings.MigrateConnectionPreferences(appOnly, primaryUser, true);
        Check(externalSettings.FindExternalAudio(oldExternal) == null &&
            externalSettings.FindExternalAudio(logicalExternal)?.Outputs.Single() ==
                AndroidOutputIdentity.FormatDeviceId(AndroidDeviceIdentity.Key(primaryUser), "speaker"),
            "a verified link moves the original card and its output to the logical key");
        undoExternal!();
        Check(externalSettings.FindExternalAudio(logicalExternal) == null && externalSettings.FindExternalAudio(oldExternal)?.Volume == 37,
            "failed verified linking can restore the exact external audio preference");
        externalSettings.RetireExternalPhone(appOnly, true);
        await externalSettings.FlushAsync();
        Check(new AndroidAudioSettingsStore(externalSettings.FilePath).ExternalAudio.Count == 0,
            "removing an App-only device also removes its saved card");
        await labels.ForgetAsync(primaryUser);
        Check(!labels.TryGet(primaryUser, out _) && labels.TryFindCachedName(appA.Package, [primaryUser]) == null
            && labels.TryGet(launcher, out _), "forgetting a catalogue clears its memory and disk entries while preserving other scopes");
        var foreground = new PairingFixtureTransport();
        await using var fileClient = new AdbClient(directory, foreground);
        var staleFileTarget = new AndroidFileTransfer(fileClient, "fixture", androidUserId: 10);
        bool stoppedFile = false;
        try { await staleFileTarget.SendAsync(scopePath, AndroidFileTransfer.Downloads, default); }
        catch (SrapException error) when (error.Code == "stale_session") { stoppedFile = true; }
        Check(stoppedFile && foreground.Pushed == 0 && foreground.Commands.SequenceEqual(["am get-current-user"]),
            "a file send on a stale Android user cannot create a staging file");
        var videoCommand = AdbVideoStreamTransport.BuildServerShellCommand("/data/local/tmp/runtime.jar",
            new VideoStreamOpenRequest(secondaryUser, appA, "01020304", new VideoServerOptions()));
        var audioCommand = ScrcpyAdbTransport.BuildServerShellCommand("/data/local/tmp/runtime.jar", "01020304", appA, true, new(), 10);
        Check(videoCommand.Contains("SONICROUTE_ANDROID_USER=10 CLASSPATH=") && audioCommand.Contains("SONICROUTE_ANDROID_USER=10 CLASSPATH="),
            "video and audio helpers receive the selected foreground user in their process environment");
        if (args.Length > 1 && !string.IsNullOrWhiteSpace(args[1]))
            await File.WriteAllTextAsync(args[1], JsonSerializer.Serialize(new
            {
                Success = true, Assertions = _checks, FixtureDirectory = directory,
                DeviceAccess = false, CleanupPerformed = false
            }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS {_checks} phone-library assertions; no ADB or device access.");
    }

    private static async Task CheckAppSmartVolumeMigrationAsync(string directory)
    {
        var saved = new AndroidDevice(new string('A', 64), "Saved App", "offline", true) { IsApp = true };
        var fresh = saved with { Serial = new string('B', 64) };
        var adb = new AndroidDevice("scope-usb", "ADB only", "device", false) { HardwareId = "scope-usb" };
        var address = System.Net.IPEndPoint.Parse("127.0.0.1:12345");
        foreach (var (global, perPhone, expected) in new (bool?, bool?, bool)[]
            { (null, null, true), (false, null, false), (true, null, true), (false, true, true), (true, false, false) })
        {
            string path = Path.Combine(directory, $"smart-{global}-{perPhone}.json");
            var file = JsonSerializer.SerializeToNode(new
            {
                Version = 3, SelectedId = "app", Phones = new[]
                {
                    new { Id = "app", Name = "", Device = saved, Apps = Array.Empty<AndroidApp>(), AppPublicKeySha256 = (string?)saved.Serial },
                    new { Id = "adb", Name = "", Device = adb, Apps = Array.Empty<AndroidApp>(), AppPublicKeySha256 = (string?)null }
                }
            })!.AsObject();
            if (global.HasValue) file["AppSmartVolumeEnabled"] = global.Value;
            if (perPhone.HasValue) file["Phones"]![0]!["DefaultSmartVolume"] = perPhone.Value;
            await File.WriteAllTextAsync(path, file.ToJsonString());
            var store = new AndroidPhoneStore(path);
            string entirePhone = AndroidApp.DeviceAudioPackage;
            Check(store.AppSmartVolumeEnabled == expected && store.IsSmartVolumeEnabled(saved, entirePhone) == expected
                && store.IsSmartVolumeEnabled(adb, entirePhone), $"old global={global}, profile={perPhone}: only the existing App inherits its effective choice");
            store.RegisterApp(fresh.Serial, address, store.ManagementRevision);
            Check(store.AppSmartVolumeEnabled && store.IsSmartVolumeEnabled(fresh, entirePhone),
                "a newly authenticated phone starts enabled even when a saved phone inherited a legacy opt-out");
            store.RegisterApp(saved.Serial, address, store.ManagementRevision);
            var reopened = new AndroidPhoneStore(path);
            Check(reopened.AppSmartVolumeEnabled == expected && reopened.IsSmartVolumeEnabled(saved, entirePhone) == expected
                && reopened.IsSmartVolumeEnabled(fresh, entirePhone), "registration, selection and disk reload retain independent migrated choices");
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Check(!json.RootElement.TryGetProperty("AppSmartVolumeEnabled", out _), "saving materializes a legacy default on its original profiles only");
        }
    }
}
