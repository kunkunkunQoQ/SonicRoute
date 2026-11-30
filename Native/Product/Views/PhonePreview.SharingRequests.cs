#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class PhonePreview
{
    private readonly Dictionary<string, (SrapSession Session, string Grant)> screenRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> openingMirrors = new(StringComparer.Ordinal);

    private (AndroidDevice Device, Task<IVirtualDisplayClient> Ready)? ExistingAdbDisplay(AndroidManagedConnection channels, bool mirror)
    {
        if (channels.Adb is not { } preferred || Displays.Count == 0) return null;
        if (Displays.FindDisplay(preferred, mirror) is { } ready) return (preferred, ready);
        if (Connections.CurrentRaw is { } attachments)
            foreach (var other in attachments)
                if (other != preferred && AndroidDeviceIdentity.SamePhysicalDevice(preferred, other) &&
                    Displays.FindDisplay(other, mirror) is { } existing && Connections.IsCurrent(other))
                    return (other, existing);
        return null;
    }

    internal AndroidDevice? ActiveMirror(AndroidManagedConnection channels)
    {
        if (ExistingAdbDisplay(channels, mirror: true) is { Ready.IsCompletedSuccessfully: true } existing
            && existing.Ready.Result.State == VirtualDisplayState.Active) return existing.Device;
        return channels.App is { } app && appTransport.Session(app) is { ScreenGrant: not null, ScreenPresentation.Frames: > 0 } ? app : null;
    }

    internal bool HasActiveVirtualDisplay(AndroidManagedConnection channels) => ExistingAdbDisplay(channels, mirror: false) != null;

    internal Task ShowMirrorAsync(AndroidDevice device, int x, int y, CancellationToken cancel) =>
        OpenMirrorAsync(device, x, y, cancel);

    private Task OpenMirrorAsync(AndroidDevice device, int x, int y, CancellationToken cancel, (SrapSession Session, string Grant)? autoRequest = null)
    {
        cancel.ThrowIfCancellationRequested();
        var channels = Connections.Get(device);
        if (channels.Profile is not { Id: var id } || channels.Device == null)
            throw ConnectionError(channels.State, AndroidErrorCode.DisplayPhoneNotConnected);
        TaskCompletionSource opening;
        lock (openingMirrors)
        {
            if (openingMirrors.TryGetValue(id, out var pending)) return pending.Task.WaitAsync(cancel);
            openingMirrors[id] = opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = RunAsync();
        return opening.Task;

        async Task RunAsync()
        {
            try
            {
                var current = Connections.Get(device);
                if (current.Profile?.Id != id) throw new SrapException("stale_session");
                var selected = autoRequest == null ? Connections.ForCurrentChannels(current, PhoneFeature.SharedScreen) : current.App;
                var session = current.App == null ? null : appTransport.Session(current.App);
                var adbMirror = ExistingAdbDisplay(current, mirror: true);
                if (autoRequest is { } pushed && (!ReferenceEquals(Connections.RequestedScreenSession(current), pushed.Session)
                    || session?.ScreenGrant != pushed.Grant || adbMirror != null))
                {
                    opening.TrySetResult();
                    return;
                }
                if (adbMirror is { } mirror)
                {
                    var existing = await mirror.Ready.WaitAsync(cancel).ConfigureAwait(false);
                    if (!Connections.IsCurrent(mirror.Device)) throw new SrapException("stale_session");
                    existing.Activate();
                }
                else if (session?.ActivateOpenScreenAsync(cancel) is { } activation) await activation.ConfigureAwait(false);
                else if (selected == null) throw new SrapException("unsupported");
                else if (selected.IsApp)
                {
                    if (!Connections.IsCurrent(selected) || session == null) throw new SrapException("stale_session");
                    await session.ViewScreenAsync(Store.GetDisplayName(selected), cancel, selected).ConfigureAwait(false);
                }
                else await OpenAdbDisplayAsync(selected, AndroidApp.DeviceAudio, x, y, cancel).ConfigureAwait(false);
                opening.TrySetResult();
            }
            catch (OperationCanceledException error) { opening.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { opening.TrySetException(error); }
            finally { lock (openingMirrors) openingMirrors.Remove(id); }
        }
    }

    internal bool CanRequestPhoneSharing(AndroidDevice device) => device.IsApp && Connections.IsCurrent(device)
        && appTransport.Session(device)?.Capabilities.Entries.GetValueOrDefault("sharing.prompt") is
            { State: "available", Scope: "local_confirmation" };

    internal bool CanRequestCooperativeAppAudio(AndroidDevice device)
    {
        var target = device.IsApp ? (Connections.IsCurrent(device) ? device : null) : Connections.BoundAppForAudio(device);
        return target != null && appTransport.Session(target)?.Capabilities.Entries.GetValueOrDefault("sharing.prompt") is
            { State: "available", Scope: "local_confirmation" };
    }

    internal async Task RequestPhoneSharingAsync(AndroidDevice device, bool screen, CancellationToken cancel)
    {
        if (!CanRequestPhoneSharing(device) || appTransport.Session(device) is not { } session)
            throw new SrapException("permission_required");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancel, session.Token, Connections.OperationToken(device));
        string kind = screen ? "screen" : "audio";
        var result = await session.RequestAsync("sharing.request", "sharing.prompt", new() { ["kind"] = kind }, request.Token)
            .ConfigureAwait(false);
        if (SrapClient.Text(result, "kind") != kind || SrapClient.Text(result, "state") != "awaiting_local_consent")
            throw new SrapException("invalid_argument");
    }

    internal async Task RequestCooperativeAppAudioAsync(AndroidDevice device, CancellationToken cancel)
    {
        var target = device.IsApp ? (Connections.IsCurrent(device) ? device : null) : Connections.BoundAppForAudio(device);
        if (target == null || appTransport.Session(target) is not { } session || !CanRequestCooperativeAppAudio(device))
            throw new SrapException("permission_required");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancel, session.Token,
            device.IsApp ? Connections.OperationToken(device) : token);
        var result = await session.RequestAsync("sharing.request", "sharing.prompt", new() { ["kind"] = "audio" }, request.Token)
            .ConfigureAwait(false);
        if (SrapClient.Text(result, "kind") != "audio" || SrapClient.Text(result, "state") != "awaiting_local_consent")
            throw new SrapException("invalid_argument");
    }

    internal async Task<AndroidAudioSource?> TryStartCooperativeAppCaptureAsync(AndroidDevice adbDevice, AndroidApp app, bool displayOwned, CancellationToken cancel)
    {
        // Only reached after the selected ADB capture explicitly reported permission denial.
        if (adbDevice.IsApp || Connections.BoundAppForAudio(adbDevice) is not { } boundApp) return null;
        var permission = Operations.AppCapture(boundApp);
        if (permission is not { LocalSourceKey: { } grantedKey }) return null;
        bool matches = app.IsDeviceAudio ? permission.IsDeviceMedia
            : string.Equals(grantedKey, app.Package, StringComparison.Ordinal);
        if (!matches) return null;
        var appTarget = permission.IsDeviceMedia ? AndroidApp.DeviceAudio
            : ResolveKnownAppMetadata(boundApp, grantedKey,
                string.Equals(app.Name, grantedKey, StringComparison.Ordinal) ? permission.Label : app.Name,
                app.IconPng);
        if (!permission.IsDeviceMedia) EnqueueAppMetadataResolution(boundApp, grantedKey);
        return await Sources.AddAsync(boundApp, appTarget, keepPhoneAudio: true, displayOwned: displayOwned).WaitAsync(cancel).ConfigureAwait(false);
    }

    // Called by the serialized source reconciler. Each local screen grant opens one viewer.
    private void StartRequestedScreenViewers()
    {
        var profiles = Store.Profiles;
        foreach (var id in screenRequests.Keys.ToArray())
            if (!profiles.Any(p => p.Id == id && appTransport.Resolve(p) is { } device &&
                ReferenceEquals(appTransport.Session(device), screenRequests[id].Session))) screenRequests.Remove(id);
        foreach (var profile in profiles)
        {
            if (appTransport.Resolve(profile) is not { } device) continue;
            var channels = Connections.Get(device);
            if (Connections.RequestedScreenSession(channels) is not { ScreenGrant: { } grant } session ||
                ExistingAdbDisplay(channels, mirror: true) != null) continue;
            if (screenRequests.TryGetValue(profile.Id, out var previous)
                && ReferenceEquals(previous.Session, session) && previous.Grant == grant) continue;
            screenRequests[profile.Id] = (session, grant);
            _ = PresentSharedScreenAsync();

            async Task PresentSharedScreenAsync()
            {
                try { await OpenMirrorAsync(device, 0, 0, session.Token, (session, grant)).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.OpenSharedScreen", error); }
            }
        }
    }
}
#endif
