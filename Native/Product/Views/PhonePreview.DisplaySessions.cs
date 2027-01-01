#if SONICROUTE_PHONE
using System.IO;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class PhonePreview
{
    private readonly Dictionary<IVirtualDisplayClient, DisplaySessionWatch> displayWatches = new();

    internal Task OpenDisplayAsync(AndroidDevice device, AndroidApp app, int x, int y) =>
        app.IsDeviceAudio ? ShowMirrorAsync(device, x, y, token) : OpenAdbDisplayAsync(device, app, x, y, token);

    private async Task OpenAdbDisplayAsync(AndroidDevice device, AndroidApp app, int x, int y, CancellationToken cancel)
    {
        if (device.IsApp) throw new SrapException("unsupported");
        if (app.IsDeviceAudio)
            app = app with { Name = Store.GetDisplayName(device) };
        var resolved = await ResolveOperationDeviceAsync(device, AndroidErrorCode.DisplayPhoneNotConnected, cancel).ConfigureAwait(false);
        if (!AndroidConnectionManager.IsRequestedAdbDisplayAttachment(device, resolved)) throw new SrapException("stale_session");
        device = resolved;
        app = await ResolveAdbAppAsync(device, app).ConfigureAwait(false);

        var (clampedX, clampedY) = ClampWindowOriginToWorkArea(x, y);
        IVirtualDisplayClient display;
        lock (operationsGate)
        {
            if (!Connections.IsCurrent(device))
                throw ConnectionError(Connections.Get(device).State, AndroidErrorCode.DisplayPhoneNotConnected);
        }
        if (app.IsDeviceAudio && Connections.BoundAppForAudio(device) is { } boundApp && appTransport.Session(boundApp) is { } boundSession)
        {
            try { await boundSession.CloseScreenAsync(cancel).ConfigureAwait(false); }
            catch (Exception error) when (!cancel.IsCancellationRequested)
            {
                // CloseScreenAsync reports remote stop errors after the local viewer has released its resources.
                ExceptionDiagnostics.Record("NativePhone.CloseSharedScreenBeforeAdb", error);
            }
        }
        cancel.ThrowIfCancellationRequested();
        display = await Displays.OpenAsync(device, app, clampedX, clampedY, Connections.OperationToken(device)).ConfigureAwait(false);
        display.Activate();

        DisplaySessionWatch watch;
        bool created = false;
        lock (displayWatches)
        {
            if (!displayWatches.TryGetValue(display, out watch!))
            {
                watch = new DisplaySessionWatch(this, display, device, app);
                displayWatches.Add(display, watch);
                created = true;
            }
        }
        if (created) _ = WatchDisplayAsync(display, watch);
    }

    private async Task WatchDisplayAsync(IVirtualDisplayClient display, DisplaySessionWatch watch)
    {
        var interactive = display as InProcessVirtualDisplayClient;
        void InputDenied() => owner.PostContinuation(() =>
        {
            if (closed == 0 && interactive?.InputPermissionDenied == true && owner is ApplicationHost host)
                host.NotifyAndroidInputDenied();
        });
        if (interactive != null)
        {
            interactive.InputDenied += InputDenied;
            if (interactive.InputPermissionDenied) InputDenied();
        }
        try { await watch.WatchAsync().ConfigureAwait(false); }
        catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.Display", error); }
        finally
        {
            if (interactive != null) interactive.InputDenied -= InputDenied;
            lock (displayWatches) displayWatches.Remove(display);
        }
    }

    internal async Task ReturnAndroidToPhoneAsync(AndroidDevice device, string package)
    {
        DisplaySessionWatch[] matching;
        lock (displayWatches)
            matching = displayWatches.Values.Where(w => w.Matches(device, package)).ToArray();
        await Task.WhenAll(matching.Select(w => w.StopReceivingAsync())).ConfigureAwait(false);
        await Displays.CloseApplicationAsync(device, package).ConfigureAwait(false);
        await Sources.RemoveApplicationAsync(device, package).ConfigureAwait(false);
    }

    private sealed class DisplaySessionWatch(PhonePreview owner, IVirtualDisplayClient client, AndroidDevice device, AndroidApp app)
    {
        private readonly object gate = new();
        private AndroidAudioSource? source;
        private Views.VirtualDisplayStatusWindow? statusWindow;
        private bool statusUpdateQueued;
        private VirtualDisplayState desired = client.State;
        private bool closed, dirty, running;
        private Task reconciliation = Task.CompletedTask;

        internal bool Matches(AndroidDevice targetDevice, string package) =>
            AndroidDeviceIdentity.Matches(device, targetDevice) && app.Package == package;
        private bool audioRestrictedNotified;

        internal async Task StopReceivingAsync()
        {
            Task pending;
            lock (gate)
            {
                closed = true;
                QueueStatusUpdateLocked();
                pending = QueueLocked();
            }
            await pending.ConfigureAwait(false);
        }

        internal async Task WatchAsync()
        {
            client.StateChanged += OnStateChanged;
            OnStateChanged(client.State);
            try { await client.Completion.ConfigureAwait(false); }
            catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.DisplayClient", error); }
            finally
            {
                client.StateChanged -= OnStateChanged;
                Task pending;
                lock (gate)
                {
                    closed = true;
                    QueueStatusUpdateLocked();
                    pending = QueueLocked();
                }
                await pending.ConfigureAwait(false);
            }
        }

        private void OnStateChanged(VirtualDisplayState state)
        {
            lock (gate)
            {
                if (closed) return;
                desired = state;
                QueueStatusUpdateLocked();
                _ = QueueLocked();
            }
        }

        private void QueueStatusUpdateLocked()
        {
            if (!statusUpdateQueued) statusUpdateQueued = owner.owner.TryPost(UpdateStatusOnUi);
        }

        private void UpdateStatusOnUi()
        {
            VirtualDisplayState state;
            bool finished;
            lock (gate)
            {
                statusUpdateQueued = false;
                state = desired;
                finished = closed || Volatile.Read(ref owner.closed) != 0;
            }
            if (finished || state is not (VirtualDisplayState.OnPhone or VirtualDisplayState.Recovering or VirtualDisplayState.Missing))
            {
                CloseStatusOnUi();
                return;
            }
            if (client.WindowHandle == 0) return;
            if (statusWindow == null || statusWindow.IsDisposed)
                statusWindow = new Views.VirtualDisplayStatusWindow(client, owner.config, owner.owner);
            statusWindow.UpdateState(state);
        }

        internal void CloseStatusOnUi()
        {
            statusWindow?.Dispose();
            statusWindow = null;
        }

        private Task QueueLocked()
        {
            dirty = true;
            if (!running)
            {
                running = true;
                reconciliation = Task.Run(ReconcileAsync);
            }
            return reconciliation;
        }

        private async Task ReconcileAsync()
        {
            try
            {
                while (true)
                {
                    bool receive;
                    AndroidAudioSource? current;
                    lock (gate)
                    {
                        if (!dirty) { running = false; return; }
                        dirty = false;
                        receive = !closed && desired is VirtualDisplayState.Active or VirtualDisplayState.Starting or VirtualDisplayState.Unknown;
                        current = source;
                    }
                    try
                    {
                        if (!receive && current != null)
                        {
                            lock (gate) { if (ReferenceEquals(source, current)) source = null; }
                            await owner.Sources.ReleaseDisplayAudioAsync(current, app.Package).ConfigureAwait(false);
                        }
                        else if (receive && current == null)
                        {
                            var live = await owner.ResolveOperationDeviceAsync(device, AndroidErrorCode.PhoneOffline, owner.token).ConfigureAwait(false);
                            if (!AndroidConnectionManager.IsRequestedAdbDisplayAttachment(device, live)) throw new SrapException("stale_session");
                            AndroidAudioSource? added;
                            try
                            {
                                added = owner.Connections.ForFeature(live, PhoneFeature.Capture, app.Package)?.IsApp == true
                                    ? await owner.TryStartCooperativeAppCaptureAsync(live, app, displayOwned: true, owner.token).ConfigureAwait(false)
                                    : null;
                                added ??= await owner.Sources.AddAsync(live, app, keepPhoneAudio: false, displayOwned: true).ConfigureAwait(false);
                            }
                            catch (Exception adbError) when (AndroidError.TryGetCode(adbError, out var code) && code == AndroidErrorCode.AudioCapturePermissionDenied)
                            {
                                added = await owner.TryStartCooperativeAppCaptureAsync(live, app, displayOwned: true, owner.token).ConfigureAwait(false);
                                if (added == null)
                                {
                                    bool hasBoundApp = owner.Connections.BoundAppForAudio(live) != null;
                                    AndroidCompatibilityLog.Record(live, "audio", hasBoundApp ? "cooperative_app_suggested" : "adb_audio_restricted");
                                    if (!audioRestrictedNotified)
                                    {
                                        audioRestrictedNotified = true;
                                        owner.owner.PostContinuation(() =>
                                        {
                                            if (Volatile.Read(ref owner.closed) == 0 && owner.owner is ApplicationHost host)
                                                host.NotifyAndroidAudioRestricted(hasBoundApp);
                                        });
                                    }
                                    continue;
                                }
                            }
                            bool shouldReleaseImmediately;
                            lock (gate)
                            {
                                shouldReleaseImmediately = closed || desired is not (VirtualDisplayState.Active or VirtualDisplayState.Starting or VirtualDisplayState.Unknown);
                                if (!shouldReleaseImmediately) source = added;
                            }
                            if (shouldReleaseImmediately)
                                await owner.Sources.ReleaseDisplayAudioAsync(added, app.Package).ConfigureAwait(false);
                        }
                    }
                    catch (Exception error) when (AndroidError.TryGetCode(error, out var captureCode)
                        && captureCode is AndroidErrorCode.AudioCaptureSilenced or AndroidErrorCode.AudioCaptureUnavailable)
                    {
                        owner.owner.PostContinuation(() =>
                        {
                            if (Volatile.Read(ref owner.closed) == 0 && owner.owner is ApplicationHost host)
                                host.NotifyAndroidCaptureNotice("Phone.Err." + captureCode);
                        });
                    }
                    catch (Exception error)
                    {
                        ExceptionDiagnostics.Record("NativePhone.DisplayAudio", error);
                    }
                }
            }
            catch
            {
                lock (gate) running = false;
            }
        }
    }
}
#endif
