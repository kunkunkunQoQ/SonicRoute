#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal enum PhoneSharingPhase { Waiting, Reviewing, Granted, Rejected, Canceled, Expired, Failed }

internal sealed record PhoneSharingRequestState(
    string ProfileId,
    SrapSession Session,
    bool Screen,
    SrapCaptureTargets? Targets,
    string TargetLabel,
    PhoneSharingPhase Phase,
    long StartedTickMs,
    long ExpiresTickMs,
    string? Message = null)
{
    internal bool IsPending => Phase is PhoneSharingPhase.Waiting or PhoneSharingPhase.Reviewing;
    internal int RemainingSeconds(long nowTickMs) =>
        !IsPending ? 0 : (int)Math.Ceiling(Math.Max(0L, ExpiresTickMs - nowTickMs) / 1000.0);
}

internal sealed partial class PhonePreview
{
    private const long SharingRequestTtlMs = 60_000L;
    private readonly Dictionary<string, (SrapSession Session, string Grant)> screenRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> openingMirrors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (SrapSession Session, SrapCaptureTargets Targets)> pendingAudioTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PhoneSharingRequestState> sharingStates = new(StringComparer.Ordinal);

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
                    SrapScreenViewer.DiagnosticSink ??= static (category, error) => ExceptionDiagnostics.RecordRateLimited(category, error);
                    var labels = new MirrorControlLabels(
                        ControllingNative: L10n.T("Phone.Mirror.ControllingNative"),
                        ControllingA11y: L10n.T("Phone.Mirror.ControllingA11y"),
                        ViewOnly: L10n.T("Phone.Mirror.ViewOnly"),
                        PausedLocal: L10n.T("Phone.Mirror.PausedLocal"),
                        PausedLocked: L10n.T("Phone.Mirror.PausedLocked"),
                        EnableControl: L10n.T("Phone.Mirror.EnableControl"),
                        PromptSent: L10n.T("Phone.Mirror.PromptSent"),
                        ResumeControl: L10n.T("Phone.Mirror.ResumeControl"),
                        PauseControl: L10n.T("Phone.Mirror.PauseControl"),
                        Back: L10n.T("Phone.Mirror.Back"),
                        Home: L10n.T("Phone.Mirror.Home"),
                        Recents: L10n.T("Phone.Mirror.Recents"),
                        Notifications: L10n.T("Phone.Mirror.Notifications"),
                        VolumeDown: L10n.T("Phone.Mirror.VolumeDown"),
                        VolumeUp: L10n.T("Phone.Mirror.VolumeUp"),
                        LockScreen: L10n.T("Phone.Mirror.LockScreen"),
                        WakeScreen: L10n.T("Phone.Mirror.WakeScreen"),
                        Topmost: L10n.T("Phone.Mirror.Topmost"),
                        Fullscreen: L10n.T("Phone.Mirror.Fullscreen"),
                        A11yKeyNotice: L10n.T("Phone.Mirror.A11yKeyNotice"),
                        DegradedMiuiNotice: L10n.T("Phone.Mirror.DegradedMiuiNotice"),
                        StoppedOnPhoneNotice: L10n.T("Phone.Mirror.StoppedOnPhoneNotice"),
                        RawKeyMode: L10n.T("Phone.Mirror.RawKeyMode"),
                        MouseMode: L10n.T("Phone.Mirror.MouseMode"),
                        SendText: L10n.T("Phone.Mirror.SendText"),
                        GetText: L10n.T("Phone.Mirror.GetText"),
                        ClipboardHelp: L10n.T("Phone.Mirror.ClipboardHelp"),
                        Copied: L10n.T("Phone.Mirror.Copied"),
                        Timing: L10n.T("Phone.Mirror.Timing"),
                        Lag: L10n.T("Phone.Mirror.Lag"))
                    {
                        ExchangeText = (live, stream, send, ct) => Clipboard.ExchangeMirrorTextAsync(live, stream, send, ct)
                    };
                    await session.ViewScreenAsync(Store.GetDisplayName(selected), cancel, selected, labels, Settings.GetStreaming(selected)).ConfigureAwait(false);
                }
                else await OpenAdbDisplayAsync(selected, AndroidApp.DeviceAudio, x, y, cancel).ConfigureAwait(false);
                opening.TrySetResult();
            }
            catch (OperationCanceledException error) { opening.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { opening.TrySetException(error); }
            finally { lock (openingMirrors) openingMirrors.Remove(id); }
        }
    }

    internal SrapSession? MirrorCapabilities(AndroidDevice device) =>
        appTransport.Session(device) is { ScreenGrant: not null } session ? session : null;

    internal bool CanRequestPhoneSharing(AndroidDevice device) => device.IsApp && Connections.IsCurrent(device)
        && appTransport.Session(device)?.Capabilities.Entries.GetValueOrDefault("sharing.prompt") is
            { State: "available", Scope: "local_confirmation" };

    internal bool CanCancelPhoneSharing(AndroidDevice? device) => device is { IsApp: true } && Connections.IsCurrent(device)
        && appTransport.Session(device)?.SupportsSharingCancel == true;

    internal bool HasReusableAppProjection(AndroidDevice? device) => device is { IsApp: true } && Connections.IsCurrent(device)
        && Operations.AppCapture(device) is { Reusable: true, LocalSourceKey: not null };

    internal bool NeedsMediaPermissionHint(AndroidDevice? device) => device is { IsApp: true } && Connections.IsCurrent(device)
        && appTransport.Session(device)?.Capabilities.Entries.GetValueOrDefault("media.control") is { State: "needs_authorization" };

    internal PhoneSharingRequestState? GetSharingState(string? profileId)
    {
        if (string.IsNullOrEmpty(profileId)) return null;
        long now = Environment.TickCount64;
        PhoneSharingRequestState? current;
        bool expiredNow = false;
        lock (sharingStates)
        {
            if (!sharingStates.TryGetValue(profileId, out current)) return null;
            if (current.Session.Token.IsCancellationRequested)
            {
                sharingStates.Remove(profileId);
                return null;
            }
            if (current.IsPending && now >= current.ExpiresTickMs)
            {
                current = current with { Phase = PhoneSharingPhase.Expired, Message = L10n.T("Phone.SharingExpired") };
                sharingStates[profileId] = current;
                expiredNow = true;
            }
        }
        if (expiredNow) Notify();
        return current;
    }

    internal void DismissSharingState(string? profileId)
    {
        if (string.IsNullOrEmpty(profileId)) return;
        bool removed;
        lock (sharingStates) removed = sharingStates.Remove(profileId);
        if (removed) Notify();
    }

    internal void RecordSharingError(string? profileId, AndroidDevice device, bool screen, SrapCaptureTargets? targets, string message)
    {
        if (string.IsNullOrEmpty(profileId) || appTransport.Session(device) is not { } session) return;
        long now = Environment.TickCount64;
        string label = ResolveSharingTargetLabel(device, screen, targets);
        lock (sharingStates)
        {
            sharingStates[profileId] = new PhoneSharingRequestState(
                profileId, session, screen, targets, label, PhoneSharingPhase.Failed, now, now, message);
        }
        Notify();
    }

    internal async Task CancelSharingRequestAsync(AndroidDevice device, CancellationToken cancel)
    {
        var channels = Connections.Get(device);
        var appDevice = channels.App;
        string? profileId = channels.Profile?.Id;
        if (appDevice == null || profileId == null || appTransport.Session(appDevice) is not { } session)
        {
            DismissSharingState(profileId);
            return;
        }
        PhoneSharingRequestState? active;
        lock (sharingStates) sharingStates.TryGetValue(profileId, out active);
        lock (pendingAudioTargets)
        {
            if (pendingAudioTargets.TryGetValue(profileId, out var pending) && ReferenceEquals(pending.Session, session))
                pendingAudioTargets.Remove(profileId);
        }
        DismissSharingState(profileId);
        if (active == null || !session.SupportsSharingCancel) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, session.Token);
        try { await session.CancelSharingAsync(active.Screen ? "screen" : "audio", linked.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private string ResolveSharingTargetLabel(AndroidDevice device, bool screen, SrapCaptureTargets? targets)
    {
        if (screen) return L10n.T("Phone.SrapScreenSharing");
        if (targets == null || targets.DeviceMedia || targets.AppKeys.Count == 0)
            return Store.GetDisplayName(device);
        return FormatAppCaptureTargetDisplay(device, targets).DisplayName;
    }

    private void RecordSharingWaiting(string? profileId, AndroidDevice device, SrapSession session, bool screen, SrapCaptureTargets? targets)
    {
        if (string.IsNullOrEmpty(profileId)) return;
        long now = Environment.TickCount64;
        string label = ResolveSharingTargetLabel(device, screen, targets);
        lock (sharingStates)
        {
            sharingStates[profileId] = new PhoneSharingRequestState(
                profileId, session, screen, targets, label, PhoneSharingPhase.Waiting, now, now + SharingRequestTtlMs);
        }
        Notify();
    }

    private void OnSharingRequestStateChanged(string profileId, SrapSession session, string kind, string state, string? reason)
    {
        bool isScreen = kind == "screen";
        bool changed = false;
        lock (sharingStates)
        {
            if (!sharingStates.TryGetValue(profileId, out var current)
                || !ReferenceEquals(current.Session, session)
                || current.Screen != isScreen)
                return;
            long now = Environment.TickCount64;
            PhoneSharingRequestState? next = state switch
            {
                "reviewing" => current with { Phase = PhoneSharingPhase.Reviewing, ExpiresTickMs = Math.Max(current.ExpiresTickMs, now + 30_000L) },
                "granted" => null,
                "rejected" => current with { Phase = PhoneSharingPhase.Rejected, Message = string.Format(L10n.T("Phone.SharingRejectedFormat"), current.TargetLabel) },
                "canceled" => current with { Phase = PhoneSharingPhase.Canceled, Message = string.Format(L10n.T("Phone.SharingCanceledFormat"), current.TargetLabel) },
                "expired" => current with { Phase = PhoneSharingPhase.Expired, Message = L10n.T("Phone.SharingExpired") },
                _ => current
            };
            if (next == null)
            {
                sharingStates.Remove(profileId);
                changed = true;
            }
            else if (!Equals(next, current))
            {
                sharingStates[profileId] = next;
                changed = true;
            }
        }
        if (state is "rejected" or "canceled" or "expired")
        {
            lock (pendingAudioTargets)
            {
                if (pendingAudioTargets.TryGetValue(profileId, out var pending) && ReferenceEquals(pending.Session, session))
                    pendingAudioTargets.Remove(profileId);
            }
        }
        if (changed) Notify();
    }

    private void ReconcileSharingStates()
    {
        lock (sharingStates)
        {
            foreach (var (profileId, current) in sharingStates.ToArray())
            {
                if (current.Session.Token.IsCancellationRequested)
                {
                    sharingStates.Remove(profileId);
                    continue;
                }
                if (current.IsPending)
                {
                    bool satisfied = current.Screen
                        ? current.Session.ScreenGrant != null
                        : current.Session.Capabilities.Capture is { LocalSourceKey: not null };
                    if (satisfied) sharingStates.Remove(profileId);
                }
            }
        }
    }

    internal bool CanRequestCooperativeAppAudio(AndroidDevice device)
    {
        var target = device.IsApp ? (Connections.IsCurrent(device) ? device : null) : Connections.BoundAppForAudio(device);
        return target != null && appTransport.Session(target)?.Capabilities.Entries.GetValueOrDefault("sharing.prompt") is
            { State: "available", Scope: "local_confirmation" };
    }

    internal Task RequestPhoneSharingAsync(AndroidDevice device, bool screen, CancellationToken cancel) =>
        RequestPhoneSharingAsync(device, screen, cancel, targets: null);

    internal async Task RequestPhoneSharingAsync(AndroidDevice device, bool screen, CancellationToken cancel, SrapCaptureTargets? targets)
    {
        if (!CanRequestPhoneSharing(device) || appTransport.Session(device) is not { } session)
            throw new SrapException("permission_required");
        string? profileId = Store.FindProfile(device)?.Id;
        if (!screen && targets != null && profileId != null)
        {
            lock (pendingAudioTargets) pendingAudioTargets[profileId] = (session, targets);
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancel, session.Token, Connections.OperationToken(device));
        string kind = screen ? "screen" : "audio";
        await session.RequestSharingAsync(kind, screen ? null : targets, request.Token).ConfigureAwait(false);
        RecordSharingWaiting(profileId, device, session, screen, screen ? null : targets);
    }

    internal Task RequestCooperativeAppAudioAsync(AndroidDevice device, CancellationToken cancel) =>
        RequestCooperativeAppAudioAsync(device, cancel, targets: null);

    internal async Task RequestCooperativeAppAudioAsync(AndroidDevice device, CancellationToken cancel, SrapCaptureTargets? targets)
    {
        var target = device.IsApp ? (Connections.IsCurrent(device) ? device : null) : Connections.BoundAppForAudio(device);
        if (target == null || appTransport.Session(target) is not { } session || !CanRequestCooperativeAppAudio(device))
            throw new SrapException("permission_required");
        string? profileId = Store.FindProfile(target)?.Id;
        if (targets != null && profileId != null)
        {
            lock (pendingAudioTargets) pendingAudioTargets[profileId] = (session, targets);
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancel, session.Token,
            device.IsApp ? Connections.OperationToken(device) : token);
        await session.RequestSharingAsync("audio", targets, request.Token).ConfigureAwait(false);
        RecordSharingWaiting(profileId, target, session, screen: false, targets);
    }

    internal AndroidAudioSource? FindActiveAppCapture(AndroidDevice device) =>
        Sources.Sources.FirstOrDefault(source => source.Device.IsApp && AndroidDeviceIdentity.Matches(source.Device, device)
            && source.Session.State.State is CaptureState.Starting or CaptureState.Receiving);

    internal SrapCaptureTargets? EffectiveAppCaptureTargets(AndroidDevice device)
    {
        var channels = Connections.Get(device);
        var appDevice = channels.App;
        if (appDevice == null) return null;
        if (appTransport.Session(appDevice)?.CaptureTargets is { } live) return live;
        if (FindActiveAppCapture(appDevice)?.CaptureTargets is { } fromSource) return fromSource;
        var perm = Operations.AppCapture(appDevice);
        if (perm == null) return null;
        return perm.IsDeviceMedia ? SrapCaptureTargets.WholeDevice
            : perm.Package != null ? new SrapCaptureTargets(false, [perm.Package]) : null;
    }

    internal (string DisplayName, byte[]? IconPng) FormatAppCaptureTargetDisplay(AndroidDevice device, SrapCaptureTargets targets)
    {
        if (targets.DeviceMedia || targets.AppKeys.Count == 0)
            return (Store.GetDisplayName(device), null);
        foreach (string pkg in targets.AppKeys) EnqueueAppMetadataResolution(device, pkg);
        var first = ResolveKnownAppMetadata(device, targets.AppKeys[0]);
        string label = targets.AppKeys.Count == 1 ? first.Name : $"{first.Name} +{targets.AppKeys.Count - 1}";
        return (label, first.IconPng);
    }

    internal async Task<(AndroidAudioSource? Source, bool WaitingConsent)> SetAppCaptureTargetsAsync(
        AndroidDevice device, SrapCaptureTargets targets, string action = "replace", CancellationToken cancel = default)
    {
        var channels = Connections.Get(device);
        var appDevice = channels.App ?? throw new SrapException("stale_session");
        var session = appTransport.Session(appDevice) ?? throw new SrapException("stale_session");
        var active = FindActiveAppCapture(appDevice);
        if (active != null && session.SupportsDynamicCaptureTargets)
        {
            if (action == "remove")
            {
                var currentTargets = session.CaptureTargets ?? active.CaptureTargets;
                if (currentTargets is { DeviceMedia: false })
                {
                    var remaining = currentTargets.AppKeys.Where(pkg => !targets.AppKeys.Contains(pkg, StringComparer.Ordinal)).ToArray();
                    if (remaining.Length == 0)
                    {
                        await Sources.RemoveAsync(active.Id).WaitAsync(cancel).ConfigureAwait(false);
                        return (null, false);
                    }
                }
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, session.Token, Connections.OperationToken(appDevice));
            var updated = await session.SetCaptureTargetsAsync(targets.DeviceMedia, targets.AppKeys, action, linked.Token).ConfigureAwait(false);
            var (label, icon) = FormatAppCaptureTargetDisplay(appDevice, updated);
            Sources.UpdateCaptureTargets(active, updated, label, icon);
            return (active, false);
        }
        var perm = session.Capabilities.Capture;
        bool canOpenNow = perm != null && (targets.DeviceMedia
            ? perm.IsDeviceMedia
            : perm.SupportsDynamicTargets || (targets.AppKeys.Count == 1 && string.Equals(perm.Package, targets.AppKeys[0], StringComparison.Ordinal)));
        if (canOpenNow)
        {
            if (action == "remove") return (null, false);
            var startApp = targets.DeviceMedia ? AndroidApp.DeviceAudio : ResolveKnownAppMetadata(appDevice, targets.AppKeys[0], perm?.Label);
            if (!targets.DeviceMedia)
                foreach (string pkg in targets.AppKeys) EnqueueAppMetadataResolution(appDevice, pkg);
            var started = await Sources.AddWithTargetsAsync(appDevice, startApp, targets.DeviceMedia ? null : targets.AppKeys, keepPhoneAudio: true)
                .WaitAsync(cancel).ConfigureAwait(false);
            var (label, icon) = FormatAppCaptureTargetDisplay(appDevice, targets);
            Sources.UpdateCaptureTargets(started, targets, label, icon);
            return (started, false);
        }
        if (CanRequestPhoneSharing(appDevice))
        {
            if (action == "remove") return (null, false);
            await RequestPhoneSharingAsync(appDevice, screen: false, cancel, targets).ConfigureAwait(false);
            return (null, true);
        }
        throw new SrapException("permission_required");
    }

    private SrapCaptureTargets? ConsumePendingAudioTargets(string profileId, SrapSession session)
    {
        lock (pendingAudioTargets)
        {
            if (pendingAudioTargets.TryGetValue(profileId, out var pending) && ReferenceEquals(pending.Session, session))
            {
                pendingAudioTargets.Remove(profileId);
                return pending.Targets;
            }
            return null;
        }
    }

    internal async Task<AndroidAudioSource?> TryStartCooperativeAppCaptureAsync(AndroidDevice adbDevice, AndroidApp app, bool displayOwned, CancellationToken cancel)
    {
        // Only reached after the selected ADB capture explicitly reported permission denial.
        if (adbDevice.IsApp || Connections.BoundAppForAudio(adbDevice) is not { } boundApp) return null;
        var permission = Operations.AppCapture(boundApp);
        if (permission == null || !permission.AllowsPackage(app.Package)) return null;
        var appTarget = app.IsDeviceAudio ? AndroidApp.DeviceAudio
            : ResolveKnownAppMetadata(boundApp, app.Package,
                string.Equals(app.Name, app.Package, StringComparison.Ordinal) ? permission.Label : app.Name,
                app.IconPng);
        if (!app.IsDeviceAudio) EnqueueAppMetadataResolution(boundApp, app.Package);
        var targets = app.IsDeviceAudio ? SrapCaptureTargets.WholeDevice : SrapCaptureTargets.ForApps([app.Package]);
        var active = FindActiveAppCapture(boundApp);
        if (active != null && permission.SupportsDynamicTargets)
        {
            var (source, _) = await SetAppCaptureTargetsAsync(boundApp, targets, "replace", cancel).ConfigureAwait(false);
            return source;
        }
        return await Sources.AddWithTargetsAsync(boundApp, appTarget, app.IsDeviceAudio ? null : [app.Package], keepPhoneAudio: true, displayOwned: displayOwned)
            .WaitAsync(cancel).ConfigureAwait(false);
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
            if (appTransport.TakeMirrorRecovery(profile.Id, device) && appTransport.Session(device) is { ScreenGrant: null } recovered &&
                CanRequestPhoneSharing(device) && ExistingAdbDisplay(channels, mirror: true) == null &&
                GetSharingState(profile.Id)?.IsPending != true)
                _ = RequestAgainAsync(recovered);

            async Task RequestAgainAsync(SrapSession current)
            {
                try { await RequestPhoneSharingAsync(device, screen: true, current.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (current.Token.IsCancellationRequested || token.IsCancellationRequested) { }
                catch (Exception error) { ExceptionDiagnostics.RecordRateLimited("NativePhone.ResumeSharedScreen", error); }
            }

            if (Connections.RequestedScreenSession(channels) is not { ScreenGrant: { } grant } session ||
                ExistingAdbDisplay(channels, mirror: true) != null) continue;
            if (screenRequests.TryGetValue(profile.Id, out var previous)
                && ReferenceEquals(previous.Session, session) && previous.Grant == grant) continue;
            screenRequests[profile.Id] = (session, grant);
            _ = PresentSharedScreenAsync();

            async Task PresentSharedScreenAsync()
            {
                try { await OpenMirrorAsync(device, 0, 0, session.Token, (session, grant)).ConfigureAwait(false); }
                catch (OperationCanceledException error)
                {
                    if (!session.Token.IsCancellationRequested)
                        ExceptionDiagnostics.RecordRateLimited("NativePhone.OpenSharedScreenCanceled", error);
                }
                catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.OpenSharedScreen", error); }
            }
        }
    }
}
#endif
