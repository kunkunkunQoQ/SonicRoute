using SonicRoute.AndroidAudio;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product;
using SonicRoute.StoreInterop;

internal static class BluetoothChecks
{
    internal static async Task RunAsync(string root)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            Console.WriteLine("SKIP native Bluetooth receiver requires Windows build 19041.");
            return;
        }
        root = Path.GetFullPath(root);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException("Use an empty test directory.");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "bluetooth-test.json");
        var config = new AndroidAudioSettingsStore(path);
        Check(!config.BluetoothReceiver.Enabled, "Bluetooth is off by default");

        var devices = BluetoothEndpoints.Discover();
        Console.WriteLine($"Paired A2DP source interfaces: {devices.Length}");
        Check(devices.All(d => BluetoothEndpoints.IsSink(d.Id) && !string.IsNullOrWhiteSpace(d.Name)
            && !d.Name.StartsWith('@') && !d.Name.Contains('\n')),
            "native discovery filters to A2DP Sink interfaces with names");
        Check(devices.Select(d => BluetoothReceiver.SourceKey(d.Id)).Distinct().Count() == devices.Length,
            "different native interfaces use independent application identities");

        var identifier = devices.FirstOrDefault()?.Id ?? @"\\?\BTHENUM#{0000110a-0000-1000-8000-00805f9b34fb}_TEST#LOCAL#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\SNK";
        var key = BluetoothReceiver.SourceKey(identifier);
        Check(key == BluetoothReceiver.SourceKey(identifier.ToLowerInvariant()), "Windows interface ID casing preserves the application identity");
        config.SetBluetoothReceiver(new(true, [new(identifier, true, false)]));
        config.RememberExternalAudio(new(key, "Saved device", null, 36, true, ["local-output", "second-output"], Resume: false));
        await config.FlushAsync();
        config = new AndroidAudioSettingsStore(path);
        Check(config.BluetoothReceiver is { Enabled: true, Devices: [{ AutoReconnect: true, Resume: false }] },
            "receiver switch, automatic reconnect and explicit disconnect survive reload");
        Check(config.FindExternalAudio(key) is { Volume: 36, Muted: true, Outputs: ["local-output", "second-output"], Visible: true },
            "device volume, mute and both output selections survive reload");

        using (var receiver = new BluetoothReceiver(config, root, () => { }))
        {
            if (devices.Length != 0)
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (receiver.Devices.Length != devices.Length) await Task.Delay(50, wait.Token);
            }
            Check(receiver.Devices.All(d => d.State == BluetoothReceiveState.Disconnected),
                "explicit disconnect prevents automatic startup connections");
            receiver.SetEnabled(false);
            await config.FlushAsync();
        }
        Check(!new AndroidAudioSettingsStore(path).BluetoothReceiver.Enabled, "disabling receiver persists");

        if (devices.Length == 0) Console.WriteLine("SKIP actual WinRT activation and endpoint test without a paired source.");
        foreach (var device in devices)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var playback = BluetoothPlayback.TryCreate(device.Id, () => { })
                ?? throw new InvalidOperationException("AudioPlaybackConnection rejected " + device.Name);
            await playback.StartAsync(deadline.Token);
            Console.WriteLine($"PASS native AudioPlaybackConnection StartAsync and disposal for {device.Name}");
        }
        CheckMonitor(devices, root);
    }

    private static void CheckMonitor(BluetoothAudioDevice[] devices, string root)
    {
        using var mta = new MtaScope();
        using var endpoints = new Endpoints();
        foreach (var device in devices)
        {
            if (BluetoothEndpoints.FindCaptureId(device.Id, activeOnly: false) is not { } id) continue;
            using var endpoint = endpoints.Open(id);
            if ((endpoint.UInt32(6) & 15) != 8) continue; // Never change a connected audio source in this check.
            BluetoothEndpoints.Verify(endpoint, device.Id);
            bool before = BluetoothEndpoints.ReadMonitor(endpoint);
            string journal = Path.Combine(root, "monitor-check");
            using (BluetoothEndpoints.Isolate(endpoint, id, device.Id, journal))
                Check(!BluetoothEndpoints.ReadMonitor(endpoint), "isolated real, unplugged A2DP endpoint monitor is off");
            Check(BluetoothEndpoints.ReadMonitor(endpoint) == before, "Windows monitor value restored on disposal");
            if (before)
            {
                using var lease = BluetoothEndpoints.Isolate(endpoint, id, device.Id, journal);
                BluetoothEndpoints.Recover(journal);
                Check(BluetoothEndpoints.ReadMonitor(endpoint) && !Directory.EnumerateFiles(journal, "*.listen").Any(),
                    "recovery restores a real endpoint monitor and removes its record");
            }
            return;
        }
        Console.WriteLine("SKIP monitor writeback without an unplugged A2DP capture endpoint.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }
}
