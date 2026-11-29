#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class PhonePreview
{
    private readonly Dictionary<string, (SrapSession Session, string Grant)> screenRequests = new(StringComparer.Ordinal);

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
        if (adbDevice.IsApp || Connections.BoundAppForAudio(adbDevice) is not { } boundApp) return null;
        var permission = Operations.AppCapture(boundApp);
        if (permission is not { LocalSourceKey: { } grantedKey }) return null;
        bool matches = app.IsDeviceAudio ? permission.IsDeviceMedia
            : string.Equals(grantedKey, app.Package, StringComparison.Ordinal);
        if (!matches) return null;
        var appTarget = permission.IsDeviceMedia ? AndroidApp.DeviceAudio : new AndroidApp(grantedKey, app.Name, 0, app.Category, app.IconPng, app.PlatformCategory);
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
            if (appTransport.Resolve(profile) is not { } device || !Connections.IsCurrent(device) ||
                appTransport.Session(device) is not { ScreenGrant: { Length: > 0 and <= 20 } grant } session ||
                session.Capabilities.Entries.GetValueOrDefault("display.mirror")?.Limits?.GetValueOrDefault("autoview") != "pc_viewer_v1")
                continue;
            if (Displays.HasOpenDisplay(device, AndroidApp.DeviceAudioPackage)) continue;
            if (!grant.All(char.IsAsciiDigit) || screenRequests.TryGetValue(profile.Id, out var previous)
                && ReferenceEquals(previous.Session, session) && previous.Grant == grant) continue;
            screenRequests[profile.Id] = (session, grant);
            _ = PresentSharedScreenAsync();

            async Task PresentSharedScreenAsync()
            {
                try { await session.ViewScreenAsync(Store.GetDisplayName(device), session.Token, device).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.OpenSharedScreen", error); }
            }
        }
    }
}
#endif
