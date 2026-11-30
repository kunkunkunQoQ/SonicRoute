using System.Text.Json;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static async Task DisplayConcurrencyAsync(string output, string? product = null)
    {
        Directory.CreateDirectory(output);
        if (product != null) await NativeMirrorReuseAsync(output, product);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var device = new AndroidDevice("display-concurrency-fixture", "Fixture", "device", false);
        var app = new AndroidApp("fixture.app", "Fixture", 1001, "other");
        var clients = new List<RetiringDisplay>();
        RetiringDisplay Create() { var client = new RetiringDisplay(); clients.Add(client); return client; }
        await using (var manager = new AndroidVirtualDisplayManager(Create))
        {
            var first = (RetiringDisplay)await manager.OpenAsync(device, app, 0, 0);
            Check(manager.HasActiveVirtualDisplay(device) && manager.FindDisplay(device, mirror: true) == null,
                "a running per-app virtual display is never a full-device mirror");
            var appChannel = device with { Serial = new string('A', 64), IsApp = true, BoundAdbKey = AndroidDeviceIdentity.Key(device) };
            bool rejected = false;
            try { await manager.OpenAsync(appChannel, app, 0, 0); } catch (SrapException e) when (e.Code == "unsupported") { rejected = true; }
            Check(rejected && clients.Count == 1 && manager.Count == 1, "an App attachment cannot create or reuse the same phone's interactive ADB window");
            var selected = device with { ConnectionTarget = "generation-1" };
            Check(!AndroidConnectionManager.IsRequestedAdbDisplayAttachment(selected, appChannel) &&
                !AndroidConnectionManager.IsRequestedAdbDisplayAttachment(selected, selected with { ConnectionTarget = "generation-2" }) &&
                AndroidConnectionManager.IsRequestedAdbDisplayAttachment(selected, selected),
                "an asynchronous interactive-window resolution accepts only its selected ADB generation");
            first.BlockDisposal = true;
            var registryProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            first.OnCancel = () =>
            {
                var query = Task.Factory.StartNew(() => manager.Count, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                registryProbe.TrySetResult(query.Wait(TimeSpan.FromSeconds(3)));
            };
            var close = manager.CloseApplicationAsync(device, app.Package);
            var replacement = await manager.OpenAsync(device, app, 0, 0).WaitAsync(safety.Token);
            await first.DisposalEntered.Task.WaitAsync(safety.Token);
            Check(!ReferenceEquals(first, replacement) && clients.Count == 2 && manager.Count == 2,
                "close followed immediately by open creates a fresh client while retaining ownership of old resources");
            bool lockAvailable;
            try { lockAvailable = await registryProbe.Task.WaitAsync(safety.Token); }
            finally { first.ReleaseDisposal.TrySetResult(); }
            await close.WaitAsync(safety.Token);
            Check(lockAvailable, "cancellation callbacks can query the registry from another thread without a lock cycle");
            Check(manager.Count == 1 && ReferenceEquals(await manager.OpenAsync(device, app, 0, 0), replacement),
                "old cleanup cannot remove the newly opened entry sharing the same identity");
        }
        var mirrorClient = new RetiringDisplay { BlockStart = true };
        await using (var mirrors = new AndroidVirtualDisplayManager(() => mirrorClient))
        {
            var deviceGeneration = device with { ConnectionTarget = "mirror-generation" };
            var opening = mirrors.OpenAsync(deviceGeneration, AndroidApp.DeviceAudio, 0, 0);
            Check(ReferenceEquals(opening, mirrors.FindDisplay(deviceGeneration, mirror: true)) && !opening.IsCompleted &&
                mirrors.FindDisplay(deviceGeneration with { ConnectionTarget = "other" }, mirror: true) == null,
                "repeat requests can await an opening mirror, scoped to its exact ADB attachment");
            mirrorClient.ReleaseStart.TrySetResult();
            await opening;
            Check(ReferenceEquals(mirrors.FindDisplay(deviceGeneration, mirror: true)?.Result, mirrorClient)
                && !mirrors.HasActiveVirtualDisplay(deviceGeneration), "a full-device mirror is reusable and is never a virtual app display");
        }

        var slowStart = new RetiringDisplay { BlockStart = true };
        var fastStart = new RetiringDisplay(); int started = 0;
        await using (var manager = new AndroidVirtualDisplayManager(() => started++ == 0 ? slowStart : fastStart))
        {
            Task<IVirtualDisplayClient> pending = manager.OpenAsync(device, app, 0, 0);
            var close = manager.CloseDeviceAsync(device);
            Check(pending.IsCanceled, "closing a starting display cancels its pending ready task immediately");
            var replacement = await manager.OpenAsync(device, app, 0, 0).WaitAsync(safety.Token);
            Check(ReferenceEquals(replacement, fastStart), "a canceled startup cannot be reused by a subsequent open");
            slowStart.ReleaseStart.TrySetResult(); await close.WaitAsync(safety.Token);
            Check(manager.Count == 1 && slowStart.Disposed, "late completion of canceled startup disposes only the retired client");
        }

        var slowDispose = new RetiringDisplay { BlockDisposal = true };
        var afterTimeout = new RetiringDisplay(); started = 0;
        await using (var manager = new AndroidVirtualDisplayManager(() => started++ == 0 ? slowDispose : afterTimeout,
            TimeSpan.FromMilliseconds(90)))
        {
            await manager.OpenAsync(device, app, 0, 0);
            bool timedOut = false;
            try { await manager.CloseApplicationAsync(device, app.Package); } catch (TimeoutException) { timedOut = true; }
            Check(timedOut && manager.Count == 1 && !slowDispose.Disposed, "close has a bounded wait and keeps unfinished disposal visible to resource guards");
            Check(ReferenceEquals(await manager.OpenAsync(device, app, 0, 0), afterTimeout), "a cleanup timeout does not make a closing client reusable");
            slowDispose.ReleaseDisposal.TrySetResult();
            await WaitUntilAsync(() => slowDispose.Disposed && manager.Count == 1, TimeSpan.FromSeconds(2));
            Check(ReferenceEquals(await manager.OpenAsync(device, app, 0, 0), afterTimeout), "late timeout cleanup leaves the replacement registered");
        }

        var completed = new RetiringDisplay { BlockDisposal = true };
        var subsequent = new RetiringDisplay(); started = 0;
        await using (var manager = new AndroidVirtualDisplayManager(() => started++ == 0 ? completed : subsequent))
        {
            await manager.OpenAsync(device, app, 0, 0);
            completed.Finished.TrySetResult(); await completed.DisposalEntered.Task.WaitAsync(safety.Token);
            Check(ReferenceEquals(await manager.OpenAsync(device, app, 0, 0), subsequent),
                "natural completion removes the old entry before asynchronous disposal as well");
            completed.ReleaseDisposal.TrySetResult();
            await WaitUntilAsync(() => completed.Disposed && manager.Count == 1, TimeSpan.FromSeconds(2));
        }
        Check(clients.All(c => c.Disposed) && slowStart.Disposed && fastStart.Disposed && slowDispose.Disposed
            && afterTimeout.Disposed && completed.Disposed && subsequent.Disposed,
            "all simulated display resources retire after completion or cancellation");
        await File.WriteAllTextAsync(Path.Combine(output, "display-concurrency.json"), JsonSerializer.Serialize(new
        { Success = true, Assertions = _checks, RealDevice = false, NativeWindows = false, ProductTimeoutSeconds = 8,
            TestTimeoutMilliseconds = 90, NewBackgroundPolling = false }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task NativeMirrorReuseAsync(string directory, string product)
    {
        // Suppress PhonePreview's ordinary device discovery and inject the same manager/registry
        // used by the shipping UI. This exercises its actual entry points without a phone or window.
        var path = Path.GetFullPath(product);
        var context = System.Runtime.Loader.AssemblyLoadContext.Default;
        System.Reflection.Assembly? Resolve(System.Runtime.Loader.AssemblyLoadContext loader, System.Reflection.AssemblyName name)
        {
            var file = Path.Combine(Path.GetDirectoryName(path)!, name.Name + ".dll");
            return File.Exists(file) ? loader.LoadFromAssemblyPath(file) : null;
        }
        context.Resolving += Resolve;
        try
        {
            var previewType = context.LoadFromAssemblyPath(path).GetType("SonicRoute.Native.Product.PhonePreview", true)!;
            var preview = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(previewType);
            const System.Reflection.BindingFlags members = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var usb = new AndroidDevice("mirror-usb", "Mirror", "device", false, "mirror-physical", "1")
                { IdentityFingerprint = "same-current-user", AndroidUserId = 0, ConnectionTarget = "usb-current" };
            var wifi = usb with { Serial = "192.0.2.8:41111", IsWifi = true, TransportId = "2", ConnectionTarget = "wifi-current" };
            var store = new AndroidPhoneStore(Path.Combine(directory, "mirror-menu-phones.json"));
            store.RememberDevice(usb);
            var discovery = new AndroidDeviceDiscovery(_ => throw new InvalidOperationException("Unexpected ADB discovery."));
            discovery.Publish([usb, wifi]);
            var manager = new AndroidConnectionManager(store, () => discovery);
            var client = new RetiringDisplay { BlockStart = true };
            int created = 0;
            await using var displays = new AndroidVirtualDisplayManager(() => { created++; return client; });
            previewType.GetField("Connections", members)!.SetValue(preview, manager);
            previewType.GetField("Displays", members)!.SetValue(preview, displays);
            previewType.GetField("openingMirrors", members)!.SetValue(preview, new Dictionary<string, TaskCompletionSource>());
            var opening = displays.OpenAsync(wifi, AndroidApp.DeviceAudio, 0, 0, manager.OperationToken(wifi));
            var current = manager.Get(usb);
            Check(current.Adb == usb && manager.IsCurrent(wifi), "USB may be preferred while the verified Wi-Fi mirror remains attached");
            var active = previewType.GetMethod("ActiveMirror", members)!;
            var show = previewType.GetMethod("ShowMirrorAsync", members)!;
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var first = (Task)show.Invoke(preview, [usb, 0, 0, cancel.Token])!;
            var second = (Task)show.Invoke(preview, [usb, 0, 0, cancel.Token])!;
            Check(!first.IsCompleted && !second.IsCompleted && active.Invoke(preview, [current]) == null,
                "two requests join the original starting mirror without reporting an active frame");
            client.ReleaseStart.TrySetResult();
            await Task.WhenAll(opening, first, second).WaitAsync(cancel.Token);
            Check(Equals(active.Invoke(preview, [current]), wifi) && client.Activations == 1 && created == 1,
                "the menu activates the original Wi-Fi mirror exactly once after USB becomes preferred");
        }
        finally { context.Resolving -= Resolve; }
    }

    private sealed class RetiringDisplay : IVirtualDisplayClient
    {
        internal bool BlockStart, BlockDisposal;
        internal bool Disposed;
        internal Action? OnCancel;
        internal readonly TaskCompletionSource ReleaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource DisposalEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseDisposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _registration;
        public Task Completion => Finished.Task;
        public Task StartAsync(AndroidDevice device, AndroidApp app, int x, int y, CancellationToken token)
        {
            _registration = token.Register(() => OnCancel?.Invoke());
            return BlockStart ? ReleaseStart.Task : Task.CompletedTask;
        }
        internal int Activations;
        public void Activate() => Activations++;
        public async ValueTask DisposeAsync()
        {
            DisposalEntered.TrySetResult();
            if (BlockDisposal) await ReleaseDisposal.Task;
            _registration.Dispose(); Disposed = true;
        }
    }
}
