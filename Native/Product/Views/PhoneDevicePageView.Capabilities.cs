#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneDevicePageView
{
    private UiMenuItem DeviceCapabilitiesMenu(string profileId, UiRect anchor)
    {
        var phone = _actions.Host.Phone;
        UiMenuItem? volumeRow = null;
        AndroidDevice? volumeProbe = null;
        bool Selected() => _active && !_busy && !IsConnectionPage && phone.Store.Profile.Id == profileId;

        List<UiMenuItem> Build()
        {
            if (!Selected()) return [];
            var profile = phone.Store.Profile;
            var channels = phone.Connections.Get(profile.LastDevice);
            var mirror = phone.ActiveMirror(channels);
            var sharing = phone.Connections.ForCurrentChannels(channels, PhoneFeature.SharingRequest);
            string package = CapturePackage(channels.App);
            var capture = channels.Device == null ? null : ActiveAudio(channels.Device, package);
            var items = new List<UiMenuItem> { UiMenuItem.Information(L10n.T("Phone.RouteAvailability")) };
            void Active(string label, string channel) =>
                items.Add(UiMenuItem.Information(string.Format(L10n.T("Phone.ActiveFeature"), L10n.T(label), channel)));
            var audio = phone.Sources.Sources.Where(s => AndroidDeviceIdentity.Matches(s.Device, profile.LastDevice) &&
                s.Session.State.State == CaptureState.Receiving).Select(s => ChannelLabel(s.Device)).Distinct().ToArray();
            if (audio.Length != 0) Active("Phone.StreamAudioLabel", string.Join(" + ", audio));
            if (mirror != null) Active("Phone.SrapScreenSharing", ChannelLabel(mirror));
            if (phone.HasActiveVirtualDisplay(channels)) Active("Phone.InteractiveDisplay", "ADB");

            foreach (var (feature, label) in PhoneAppPresentation.Features)
            {
                if (feature == PhoneFeature.Volume)
                {
                    volumeRow = VolumeMenu(channels, profileId);
                    volumeProbe = phone.Connections.VolumeProbeTarget(channels);
                    items.Add(volumeRow);
                    continue;
                }

                var route = feature switch
                {
                    PhoneFeature.Capture when capture != null => capture.Device,
                    PhoneFeature.SharedScreen when mirror != null => mirror,
                    PhoneFeature.SharingRequest => sharing,
                    _ => phone.Connections.ForCurrentChannels(channels, feature, feature == PhoneFeature.Capture ? package : null)
                };
                bool consent = route == null && sharing != null && feature is PhoneFeature.Capture or PhoneFeature.SharedScreen;
                var target = route ?? (consent ? sharing : null);
                string title = L10n.T(feature == PhoneFeature.Capture && capture != null ? "Phone.SrapCaptureStop" : label)
                    + " · " + ChannelLabel(target);
                if (consent) title += " · " + L10n.T("Phone.RequiresPhoneConsent");

                void Run(Action<AndroidDevice> action)
                {
                    if (Selected() && target != null && phone.Connections.IsCurrent(target)) action(target);
                }
                UiMenuItem ActionRow(UiIcon icon, Action<AndroidDevice> action) => new()
                {
                    Text = title, Icon = icon, Enabled = target != null, Click = () => Run(action)
                };
                UiMenuItem Request(string key, bool screen) => new() { Text = L10n.T(key),
                    Click = () => Run(d => { if (phone.CanRequestPhoneSharing(d)) RequestSharing(d, screen); }) };

                items.Add(feature switch
                {
                    PhoneFeature.Catalog => ActionRow(UiIcon.Apps, OpenCatalog),
                    PhoneFeature.Capture => ActionRow(capture == null ? UiIcon.Headphones : UiIcon.Pause, d =>
                    {
                        if (CapturePackage(phone.Connections.Get(d).App) == package && ReferenceEquals(ActiveAudio(d, package), capture))
                            HandleAppDeviceAction("phone.app.sound", anchor);
                    }),
                    PhoneFeature.SharedScreen => ActionRow(UiIcon.Phone, _ => HandleAppDeviceAction("phone.app.screen", anchor)),
                    PhoneFeature.RouteTest => ActionRow(UiIcon.Speaker, d =>
                    {
                        if (phone.Operations.CanTestRoute(d)) HandleAppDeviceAction("phone.app.test", anchor);
                    }),
                    PhoneFeature.Files => ActionRow(UiIcon.Folder, d =>
                    {
                        if (!CurrentAdb(d)) return;
                        if (!_showFileBrowser || _choosingPhoneFolder) OpenAndroidPicker(d, profile.ReceiveFolder, chooseFolder: false);
                        _scroll.Offset = _scroll.MaxOffset;
                        _actions.Invalidate();
                    }),
                    PhoneFeature.SharingRequest => new UiMenuItem { Text = title, Enabled = target != null,
                        SubItems = target == null ? null : [Request("Phone.PlayPhoneAudio", false), Request("Phone.SrapScreenSharing", true)] },
                    _ => UiMenuItem.Information(title, route != null)
                });
            }
            if (channels.App != null && PcListeningMenu(channels.App, profileId) is { } listen)
            {
                items.Add(UiMenuItem.Separator());
                items.Add(listen);
            }
            return items;
        }

        return new() { Text = L10n.T("Phone.DeviceCapabilities"), BuildSubItems = Build, SubmenuOpened = child =>
        {
            if (volumeRow is { } row && volumeProbe is { } target)
                _ = UpdateVolumeAsync(child, row, target);
        } };

        async Task UpdateVolumeAsync(PopupMenuWindow child, UiMenuItem previous, AndroidDevice target)
        {
            var read = CancellationTokenSource.CreateLinkedTokenSource(phone.Lifetime);
            child.Closed += read.Cancel;
            try { await phone.Connections.ProbeVolumeAsync(target, read.Token).ConfigureAwait(false); }
            finally
            {
                if (!_actions.Host.TryPost(() =>
                {
                    child.Closed -= read.Cancel;
                    if (!read.IsCancellationRequested && Selected() && child.Handle != 0)
                        child.UpdateItem(previous, VolumeMenu(phone.Connections.Get(phone.Store.Profile.LastDevice), profileId));
                    read.Dispose();
                })) read.Dispose();
            }
        }
    }

    private static string ChannelLabel(AndroidDevice? device) =>
        device == null ? L10n.T("Phone.ChannelUnavailable") : device.IsApp ? "App" : "ADB";
}
#endif
