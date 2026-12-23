#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;

namespace SonicRoute.Native.Product.Views;

internal static class PhoneAppPresentation
{
    internal static readonly (PhoneFeature Feature, string Label)[] Features =
    [
        (PhoneFeature.Catalog, "Phone.AppCatalog"), (PhoneFeature.Outputs, "Phone.AudioOutputs"),
        (PhoneFeature.Capture, "Phone.PlayPhoneAudio"), (PhoneFeature.Playback, "Phone.PcAppPlayback"),
        (PhoneFeature.Volume, "Phone.SrapVolume"), (PhoneFeature.RouteTest, "Phone.SrapSelectOutput"), (PhoneFeature.Media, "Phone.MediaDefaultTitle"),
        (PhoneFeature.VirtualDisplay, "Phone.InteractiveDisplay"), (PhoneFeature.SharedScreen, "Phone.SrapScreenSharing"),
        (PhoneFeature.Clipboard, "Phone.ClipboardSyncTitle"), (PhoneFeature.Files, "Phone.Files"),
        (PhoneFeature.SharingRequest, "Phone.SharePermission")
    ];

    internal static string PolicyLabel(AndroidConnectionPolicy mode) => L10n.T(mode switch
    {
        AndroidConnectionPolicy.PreferAdb => "Phone.SrapAliasPreferAdb",
        AndroidConnectionPolicy.PreferApp => "Phone.SrapAliasPreferApp",
        AndroidConnectionPolicy.AdbOnly => "Phone.AdbOnly",
        AndroidConnectionPolicy.AppOnly => "Phone.AppOnly",
        _ => "Phone.AutomaticChannels"
    });

    internal static bool NeedsAdbRepair(AndroidPhoneProfile profile, AndroidDevice? online) =>
        online == null && profile.LastDevice is { IsApp: false }
        && profile.ConnectionPolicy != AndroidConnectionPolicy.AppOnly
        && (profile.AdbWirelessPairingRequired || profile.AdbBindingRevoked);

    internal static bool NeedsRepair(AndroidPhoneProfile profile, AndroidDevice? online) =>
        online == null && (NeedsAdbRepair(profile, online) || profile is { LastDevice.IsApp: true, AppTrustRevoked: true });

    internal static string ConnectionLabel(AndroidPhoneProfile profile, AndroidDevice? online, bool cooperativeAppOnline = false,
        string? pending = null, PhonePreview.AdbOfflineHint offlineHint = PhonePreview.AdbOfflineHint.None, bool compact = false)
    {
        if (online != null)
            return L10n.T(cooperativeAppOnline ? "Phone.ConnectedDual" : online.IsApp ? "Phone.ConnectedApp" : "Phone.ConnectedAdb");
        if (pending != null) return L10n.T(pending);
        if (NeedsRepair(profile, online)) return L10n.T("Phone.NeedsRepair");
        if (profile.ManuallyDisconnected) return L10n.T("Phone.Disconnected");
        if (offlineHint == PhonePreview.AdbOfflineHint.WirelessDebuggingOff)
            return L10n.T(compact ? "Phone.WirelessDebugOffShort" : "Phone.WirelessDebugOffStatus");
        if (offlineHint == PhonePreview.AdbOfflineHint.EndpointUnreachable)
            return L10n.T(compact ? "Phone.Disconnected" : "Phone.WirelessPortUnreachableStatus");
        return L10n.T("Phone.Disconnected");
    }

    internal static string OutputLabel(AndroidOutputSink sink, string phoneName) => sink.Kind switch
    {
        AndroidOutputSinkKind.Current => L10n.T("Phone.NativeAudioOutput"),
        AndroidOutputSinkKind.Speaker => string.Format(L10n.T("Phone.PcDropSpeakerTitle"), phoneName),
        AndroidOutputSinkKind.Bluetooth => string.Format(L10n.T("Phone.BluetoothOutputFormat"),
            sink.Name == "蓝牙音频设备" ? L10n.T("Phone.BluetoothAudioDevice") : sink.Name, phoneName),
        _ => $"{sink.Name} · {phoneName}"
    };

    private static int PlatformCategory(AndroidApp app) => app.PlatformCategory >= 0 ? app.PlatformCategory : app.Package switch
    {
        "cn.wenyu.bodian" or "com.netease.cloudmusic" or "com.tencent.qqmusic" => 1,
        "tv.danmaku.bili" or "com.ss.android.ugc.aweme" => 2,
        "com.tencent.mm" or "com.tencent.mobileqq" => 4,
        "com.miHoYo.Yuanshen" => 0,
        _ => -1
    };

    internal static string Category(AndroidApp app) => PlatformCategory(app) switch
    {
        0 => "games",
        1 or 2 or 3 => "media",
        4 => "social",
        _ => app.Category
    };

    internal static string Description(AndroidApp app) => app.IsDeviceAudio ? L10n.T("Phone.DeviceAudioDescription") : L10n.T(PlatformCategory(app) switch
    {
        1 => "Phone.Cat.MediaMusic",
        2 => "Phone.Cat.MediaVideo",
        3 => "Phone.Cat.MediaImage",
        _ => Category(app) switch
        {
            "media" => "Phone.Cat.Media",
            "games" => "Phone.Cat.GameAudio",
            "social" => "Phone.Cat.SocialChat",
            _ => "Phone.Cat.OtherApp"
        }
    });
}
#endif
