#if SONICROUTE_PHONE
using System;
using System.Collections.Generic;
using SonicRoute.Core.Models;
using SonicRoute.AndroidAudio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal enum PhoneDropAction { ComputerOnly, SharedPlay, AppReplace, AppAdd, RequestConsent }

/// <summary>
/// Screen-space cross-device drag coordinator between QuickPanelWindow (PC apps) and PhoneAudioWindowView drop zones.
/// Pure managed state with zero idle timers, reflection, or unsafe code.
/// </summary>
internal static class CrossDeviceDragHost
{
    internal sealed record SystemDrag(string ProfileId, AndroidDevice? Device, string? SourceId = null);
    internal static SystemDrag? DraggedSystem { get; private set; }
    private sealed record TargetEntry(Func<int, int, string?> HitTest, Action<AudioAppInfo, string> OnDrop,
        Action<SystemDrag, string> OnSystemDrop);

    private sealed class Registration(Func<int, int, string?> hitTest) : IDisposable
    {
        public void Dispose() => UnregisterTarget(hitTest);
    }

    private static readonly object Gate = new();
    private static readonly List<TargetEntry> Targets = new();

    internal static bool IsDragging { get; private set; }
    internal static AudioAppInfo? DraggedApp { get; private set; }
    internal static string? ActiveZone { get; private set; }
    internal static int ScreenX { get; private set; }
    internal static int ScreenY { get; private set; }

    internal static event Action? StateChanged;

    internal static bool ContainsScreenPoint(LayeredWindow? window, int x, int y)
    {
        if (window is not { IsPanelOpen: true }) return false;
        var (localX, localY) = window.ScreenToDip(x, y);
        return localX >= 0 && localX < window.WidthDip && localY >= 0 && localY < window.HeightDip;
    }

    internal static async Task FinishAndroidDropAsync(
        ApplicationHost host,
        AndroidDevice device,
        AndroidApp app,
        bool? shared,
        int x,
        int y,
        bool returnToPhone = false,
        PhoneDropAction? appDropAction = null,
        bool fromQuickPanel = false)
    {
        try
        {
            if (returnToPhone)
            {
                if (device.IsApp && !fromQuickPanel && !app.IsDeviceAudio
                    && host.Phone.FindActiveAppCapture(device) is { CaptureTargets: { DeviceMedia: false, AppKeys.Count: > 1 } multi }
                    && multi.ContainsApp(app.Package))
                {
                    await host.Phone.SetAppCaptureTargetsAsync(device, SrapCaptureTargets.ForApps([app.Package]), "remove", host.Phone.Lifetime).ConfigureAwait(false);
                }
                else if (device.IsApp && host.Phone.FindActiveAppCapture(device) is { } activeApp)
                {
                    await host.Phone.Sources.RemoveAsync(activeApp.Id).ConfigureAwait(false);
                }
                else
                {
                    await host.Phone.ReturnAndroidToPhoneAsync(device, app.Package).ConfigureAwait(false);
                }
            }
            else if (shared is { } keepPhoneAudio)
            {
                if (!host.Phone.Connections.IsCurrent(device)) throw new SrapException("stale_session");
                var target = host.Phone.Connections.ForFeature(device, PhoneFeature.Capture, app.Package);
                if (target == null)
                {
                    var sharer = host.Phone.Connections.ForFeature(device, PhoneFeature.SharingRequest);
                    if (sharer != null && keepPhoneAudio)
                    {
                        var requestedTargets = app.IsDeviceAudio ? SrapCaptureTargets.WholeDevice : SrapCaptureTargets.ForApps([app.Package]);
                        bool busy = false;
                        try { await host.Phone.RequestPhoneSharingAsync(sharer, screen: false, host.Phone.Lifetime, requestedTargets).ConfigureAwait(false); }
                        catch (SrapException srap) when (srap.Code == "busy") { busy = true; }
                        string targetLabel = app.IsDeviceAudio ? host.Phone.Store.GetDisplayName(sharer) : app.Name;
                        string notice = busy
                            ? L10n.T("Phone.SharingBusy")
                            : string.Format(L10n.T("Phone.WaitPhoneSharingFormat"), targetLabel);
                        if (busy && host.Phone.Store.FindProfile(sharer)?.Id is { } busyProfile)
                            host.Phone.RecordSharingError(busyProfile, sharer, screen: false, requestedTargets, notice);
                        host.TryPost(() => host.PublishOsd(L10n.T("Phone.AudioWindowTitle"), notice, success: !busy));
                        return;
                    }
                    throw new SrapException("permission_required");
                }
                if (target.IsApp && !keepPhoneAudio)
                    target = host.Phone.Connections.Get(device).Adb ?? throw new SrapException("unsupported");
                device = target;
                if (device.IsApp)
                {
                    var perm = host.Phone.Operations.AppCapture(device);
                    var activeApp = host.Phone.FindActiveAppCapture(device);
                    if (perm?.SupportsDynamicTargets == true && activeApp != null)
                    {
                        var currentTargets = host.Phone.EffectiveAppCaptureTargets(device);
                        if (app.IsDeviceAudio)
                        {
                            await host.Phone.SetAppCaptureTargetsAsync(device, SrapCaptureTargets.WholeDevice, "replace", host.Phone.Lifetime).ConfigureAwait(false);
                        }
                        else if (appDropAction == PhoneDropAction.AppReplace)
                        {
                            await host.Phone.SetAppCaptureTargetsAsync(device, SrapCaptureTargets.ForApps([app.Package]), "replace", host.Phone.Lifetime).ConfigureAwait(false);
                        }
                        else if (appDropAction == PhoneDropAction.AppAdd || currentTargets is { DeviceMedia: false })
                        {
                            if (currentTargets?.ContainsApp(app.Package) != true)
                                await host.Phone.SetAppCaptureTargetsAsync(device, SrapCaptureTargets.ForApps([app.Package]), "add", host.Phone.Lifetime).ConfigureAwait(false);
                        }
                        else
                        {
                            await host.Phone.SetAppCaptureTargetsAsync(device, SrapCaptureTargets.ForApps([app.Package]), "replace", host.Phone.Lifetime).ConfigureAwait(false);
                        }
                        return;
                    }
                }
                if (!device.IsApp) app = await host.Phone.ResolveAdbAppAsync(device, app).ConfigureAwait(false);
                try
                {
                    await host.Phone.Sources.AddAsync(device, app, keepPhoneAudio).ConfigureAwait(false);
                }
                catch (Exception adbError) when (!device.IsApp
                    && AndroidError.TryGetCode(adbError, out var code) && code == AndroidErrorCode.AudioCapturePermissionDenied)
                {
                    if (await host.Phone.TryStartCooperativeAppCaptureAsync(device, app, displayOwned: false, host.Phone.Lifetime).ConfigureAwait(false) != null)
                        return;
                    if (host.Phone.CanRequestCooperativeAppAudio(device))
                    {
                        var requestedTargets = app.IsDeviceAudio ? SrapCaptureTargets.WholeDevice : SrapCaptureTargets.ForApps([app.Package]);
                        bool busy = false;
                        try { await host.Phone.RequestCooperativeAppAudioAsync(device, host.Phone.Lifetime, requestedTargets).ConfigureAwait(false); }
                        catch (SrapException srap) when (srap.Code == "busy") { busy = true; }
                        string notice = L10n.T(busy ? "Phone.SharingBusy" : "Phone.CooperativeAppAudioRequested");
                        host.TryPost(() => host.PublishOsd(L10n.T("Phone.AudioWindowTitle"), notice, success: !busy));
                        return;
                    }
                    throw;
                }
            }
            else
            {
                if (!host.Phone.Connections.IsCurrent(device)) throw new SrapException("stale_session");
                if (app.IsDeviceAudio)
                {
                    if (host.Phone.Connections.ForFeature(device, PhoneFeature.SharedScreen) != null)
                    {
                        await host.Phone.ShowMirrorAsync(device, x, y, host.Phone.Lifetime).ConfigureAwait(false);
                    }
                    else if (host.Phone.Connections.ForFeature(device, PhoneFeature.SharingRequest) is { } sharer)
                    {
                        bool busy = false;
                        try { await host.Phone.RequestPhoneSharingAsync(sharer, screen: true, host.Phone.Lifetime).ConfigureAwait(false); }
                        catch (SrapException srap) when (srap.Code == "busy") { busy = true; }
                        string notice = L10n.T(busy ? "Phone.SharingBusy" : "Phone.WaitPhoneScreenSharing");
                        if (busy && host.Phone.Store.FindProfile(sharer)?.Id is { } busyProfile)
                            host.Phone.RecordSharingError(busyProfile, sharer, screen: true, null, notice);
                        host.TryPost(() => host.PublishOsd(L10n.T("Phone.AudioWindowTitle"), notice, success: !busy));
                    }
                    else
                    {
                        throw new SrapException("unsupported");
                    }
                }
                else
                {
                    var display = host.Phone.Connections.ForFeature(device, PhoneFeature.VirtualDisplay);
                    if (display == null)
                    {
                        if (device.IsApp)
                        {
                            string hint = L10n.T("Phone.AppVirtualDisplayRequiresAdb");
                            if (host.Phone.Store.FindProfile(device)?.Id is { } pid)
                                host.Phone.RecordSharingError(pid, device, screen: true, null, hint);
                            host.TryPost(() => host.PublishOsd(L10n.T("Phone.AudioWindowTitle"), hint, success: false));
                            return;
                        }
                        throw new SrapException("unsupported");
                    }
                    await host.Phone.OpenDisplayAsync(display, app, x, y).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            host.TryPost(() => host.PublishOsd(L10n.T("Phone.AudioWindowTitle"), PhonePreview.TranslateError(ex), success: false));
        }
    }

    internal static IDisposable RegisterTarget(Func<int, int, string?> hitTestDropZone, Action<AudioAppInfo, string> onDrop,
        Action<SystemDrag, string> onSystemDrop)
    {
        ArgumentNullException.ThrowIfNull(hitTestDropZone);
        ArgumentNullException.ThrowIfNull(onDrop);
        lock (Gate)
        {
            Targets.RemoveAll(t => ReferenceEquals(t.HitTest, hitTestDropZone));
            Targets.Add(new TargetEntry(hitTestDropZone, onDrop, onSystemDrop));
        }
        return new Registration(hitTestDropZone);
    }

    internal static void UnregisterTarget(Func<int, int, string?> hitTestDropZone)
    {
        lock (Gate)
        {
            Targets.RemoveAll(t => ReferenceEquals(t.HitTest, hitTestDropZone));
        }
    }

    internal static void BeginDrag(AudioAppInfo app, float screenX, float screenY)
        => BeginDragCore(app, null, screenX, screenY);

    internal static void BeginSystemDrag(SystemDrag system, float screenX, float screenY)
        => BeginDragCore(null, system, screenX, screenY);

    private static void BeginDragCore(AudioAppInfo? app, SystemDrag? system, float screenX, float screenY)
    {
        int sx = (int)MathF.Round(screenX);
        int sy = (int)MathF.Round(screenY);
        string? zone;
        lock (Gate)
        {
            IsDragging = true;
            DraggedApp = app;
            DraggedSystem = system;
            ScreenX = sx;
            ScreenY = sy;
            zone = HitTestLocked(sx, sy);
            ActiveZone = zone;
        }
        StateChanged?.Invoke();
    }

    internal static string? UpdateDrag(int screenX, int screenY)
    {
        bool changed = false;
        string? zone;
        lock (Gate)
        {
            if (!IsDragging) return null;
            ScreenX = screenX;
            ScreenY = screenY;
            zone = HitTestLocked(screenX, screenY);
            if (!string.Equals(ActiveZone, zone, StringComparison.Ordinal))
            {
                ActiveZone = zone;
                changed = true;
            }
        }
        if (changed) StateChanged?.Invoke();
        return zone;
    }

    internal static bool EndDrag(int screenX, int screenY)
    {
        AudioAppInfo? app;
        SystemDrag? system;
        TargetEntry? matchedTarget = null;
        string? matchedZone = null;

        lock (Gate)
        {
            if (!IsDragging || DraggedApp == null && DraggedSystem == null)
            {
                ClearLocked();
                return false;
            }

            app = DraggedApp;
            system = DraggedSystem;
            for (int i = Targets.Count - 1; i >= 0; i--)
            {
                string? zone = Targets[i].HitTest(screenX, screenY);
                if (!string.IsNullOrEmpty(zone))
                {
                    matchedTarget = Targets[i];
                    matchedZone = zone;
                    break;
                }
            }
            ClearLocked();
        }

        StateChanged?.Invoke();
        if (matchedTarget != null && matchedZone != null)
        {
            if (system != null) matchedTarget.OnSystemDrop(system, matchedZone);
            else matchedTarget.OnDrop(app!, matchedZone);
            return true;
        }
        return false;
    }

    internal static void CancelDrag()
    {
        bool wasDragging;
        lock (Gate)
        {
            wasDragging = IsDragging;
            if (!wasDragging) return;
            ClearLocked();
        }
        StateChanged?.Invoke();
    }

    private static string? HitTestLocked(int screenX, int screenY)
    {
        for (int i = Targets.Count - 1; i >= 0; i--)
        {
            string? zone = Targets[i].HitTest(screenX, screenY);
            if (!string.IsNullOrEmpty(zone)) return zone;
        }
        return null;
    }

    private static void ClearLocked()
    {
        IsDragging = false;
        DraggedApp = null;
        DraggedSystem = null;
        ActiveZone = null;
    }
}
#endif
