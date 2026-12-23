#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneAudioWindowView
{
    private const string SystemBoth = "system.both";
    private bool _systemZones;
    internal bool IsAndroidPanel => !_linkSelected && _windowsSelected == null;

    internal CrossDeviceDragHost.SystemDrag SystemTarget()
    {
        var phone = _host.Phone;
        var profile = phone.Store.Profile;
        return new(profile.Id, phone.Connections.ForFeature(profile.LastDevice, PhoneFeature.Playback));
    }

    private void BuildSystemZones()
    {
        var area = _dropAreaRect.Deflate(5f);
        _dropZones.Add(new(SystemBoth, area,
            L10n.T("Phone.SystemBoth"), L10n.T("Phone.SystemBothHint"), AndroidOutputSinkKind.Current));
    }

    private void SystemFailed(string profile, string message) => _host.TryPost(() =>
    {
        if (!IsPanelOpen || !IsAndroidPanel || _host.Phone.Store.Profile.Id != profile) return;
        _dropStatusMessage = message;
        _host.PublishOsd(L10n.T("Phone.SystemAudio"), message, success: false);
        Invalidate();
    });

    private void HandleSystemDrop(CrossDeviceDragHost.SystemDrag drag, string mode)
    {
        if (!IsPanelOpen || !IsAndroidPanel || drag.Device == null || mode != SystemBoth) return;
        _externalDragHoverZone = null;
        _ = RunSystemDropAsync(drag, drag.Device);
    }

    private async Task RunSystemDropAsync(CrossDeviceDragHost.SystemDrag drag, AndroidDevice device)
    {
        try
        {
            var phone = _host.Phone;
            var current = SystemTarget();
            if (current.ProfileId != drag.ProfileId || current.Device == null ||
                !AndroidDeviceIdentity.SameAttachment(current.Device, device)) return;
            var stream = drag.SourceId == null ? phone.SystemStream(drag.ProfileId) : phone.FindSystemSource(drag.SourceId);
            if (stream == null && drag.SourceId == null)
                await phone.StartSystemAsync(drag.ProfileId, device).ConfigureAwait(false);
            else if (stream is { Playing: true } && _host.Audio.ExternalAudio is { } bridge)
                await Task.Run(() => bridge.AddSystemPhoneAsync(stream, device)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SystemFailed(drag.ProfileId, PhonePreview.TranslateError(ex)); }
    }

    internal List<UiMenuItem> SystemMenu()
    {
        var drag = SystemTarget();
        if (drag.Device == null) return [UiMenuItem.Information(L10n.T("Phone.DetailConnectPhoneFirst"))];
        var stream = _host.Phone.SystemStream(drag.ProfileId);
        List<UiMenuItem> items =
        [
            UiMenuItem.Information(L10n.T("Phone.SystemAudio") + " · " + _host.Phone.Store.GetProfileDisplayName(_host.Phone.Store.Profile)),
            new() { Text = L10n.T("Phone.SystemBoth"), Checked = stream != null,
                Click = () => HandleSystemDrop(drag, SystemBoth) }
        ];
        if (stream != null) items.Add(new() { Text = L10n.T("Phone.StopPcAudioOnPhone"), Click = stream.Stop });
        return items;
    }
}
#endif
