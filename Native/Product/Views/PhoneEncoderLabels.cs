#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product.Views;

internal static class PhoneEncoderLabels
{
    internal static string GetAudioDecoderFullLabel(string? decoder) => decoder switch
    {
        AndroidStreamSettings.ConcentusDecoder => string.Format(L10n.T("Phone.StreamDecoderManaged"), "Concentus Opus"),
        AndroidStreamSettings.RawPcmDecoder => string.Format(L10n.T("Phone.StreamDecoderRawPcm"), "Raw PCM"),
        _ => L10n.T("Phone.StreamDecoderAutomatic")
    };

    internal static (string Short, string Full) GetAudioDecoderCompactLabel(string? decoder) => decoder switch
    {
        AndroidStreamSettings.ConcentusDecoder => ("Opus (Concentus)", GetAudioDecoderFullLabel(decoder)),
        AndroidStreamSettings.RawPcmDecoder => (L10n.T("Phone.StreamAudioModeRaw"), GetAudioDecoderFullLabel(decoder)),
        _ => (L10n.T("Phone.StreamAutoShort"), GetAudioDecoderFullLabel(decoder))
    };

    internal static string GetVideoDecoderFullLabel(string? decoder) => decoder switch
    {
        AndroidStreamSettings.WindowsVideoDecoder => string.Format(L10n.T("Phone.StreamDecoderAccelerated"), "Microsoft H.264 / D3D11"),
        AndroidStreamSettings.SoftwareVideoDecoder => string.Format(L10n.T("Phone.StreamDecoderSoftware"), "Microsoft H.264 / CPU"),
        AndroidStreamSettings.WindowsHevcDecoder => string.Format(L10n.T("Phone.StreamDecoderHevc"), "Microsoft HEVC"),
        _ => L10n.T("Phone.StreamDecoderAutomatic")
    };

    internal static (string Short, string ModeShort, string Full) GetVideoDecoderCompactLabel(string? decoder) => decoder switch
    {
        AndroidStreamSettings.WindowsVideoDecoder => ($"H.264 · {L10n.T("Phone.StreamDecoderHardwareShort")}", L10n.T("Phone.StreamDecoderHardwareShort"), GetVideoDecoderFullLabel(decoder)),
        AndroidStreamSettings.SoftwareVideoDecoder => ($"H.264 · {L10n.T("Phone.StreamDecoderSoftwareShort")}", L10n.T("Phone.StreamDecoderSoftwareShort"), GetVideoDecoderFullLabel(decoder)),
        AndroidStreamSettings.WindowsHevcDecoder => ($"H.265 · {L10n.T("Phone.StreamDecoderHardwareShort")}", L10n.T("Phone.StreamDecoderHardwareShort"), GetVideoDecoderFullLabel(decoder)),
        _ => ($"H.264 · {L10n.T("Phone.StreamAutoShort")}", L10n.T("Phone.StreamAutoShort"), GetVideoDecoderFullLabel(decoder))
    };

    internal static (string? VendorKey, AndroidEncoderKind FallbackKind) ClassifyEncoder(string name)
    {
        if (Starts(name, "c2.qti.", "c2.qcom.", "omx.qcom.")) return ("Phone.StreamVendorQualcomm", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.mtk.", "omx.mtk.")) return ("Phone.StreamVendorMediaTek", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.exynos.", "omx.exynos.", "c2.samsung.", "omx.sec.")) return ("Phone.StreamVendorSamsung", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.hisi.", "omx.hisi.", "c2.kirin.")) return ("Phone.StreamVendorHiSilicon", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.unisoc.", "c2.sprd.", "omx.sprd.")) return ("Phone.StreamVendorUnisoc", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.rk.", "omx.rk.")) return ("Phone.StreamVendorRockchip", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.amlogic.", "omx.amlogic.")) return ("Phone.StreamVendorAmlogic", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.google.", "omx.google.")) return ("Phone.StreamVendorGoogle", AndroidEncoderKind.Software);
        if (Starts(name, "c2.android.", "omx.android.")) return ("Phone.StreamVendorAndroid", AndroidEncoderKind.Software);
        return (null, AndroidEncoderKind.Unknown);

        static bool Starts(string value, params string[] prefixes) =>
            prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    internal static (string Full, string? Compact) FormatEncoderLabels(string name, AndroidEncoderKind reportedKind)
    {
        var (vendorKey, fallbackKind) = ClassifyEncoder(name);
        var effectiveKind = reportedKind != AndroidEncoderKind.Unknown ? reportedKind : fallbackKind;
        string kindText = effectiveKind switch
        {
            AndroidEncoderKind.Hardware => L10n.T("Phone.StreamEncoderHardware"),
            AndroidEncoderKind.Software => L10n.T("Phone.StreamEncoderSoftware"),
            _ => L10n.T("Phone.StreamEncoderCustom")
        };
        string? compact = null;
        bool isHevc = name.Contains(".hevc", StringComparison.OrdinalIgnoreCase) || name.Contains(".h265", StringComparison.OrdinalIgnoreCase);
        if (isHevc)
        {
            compact = name.EndsWith(".cq", StringComparison.OrdinalIgnoreCase) ? "H.265 CQ"
                : name.EndsWith(".hdr", StringComparison.OrdinalIgnoreCase) ? "H.265 HDR" : "H.265";
            string format = compact switch
            {
                "H.265 CQ" => L10n.T("Phone.StreamEncoderHevcCq"),
                "H.265 HDR" => L10n.T("Phone.StreamEncoderHevcHdr"),
                _ => "H.265"
            };
            kindText = format + " · " + kindText;
        }
        string? vendor = vendorKey != null && effectiveKind != AndroidEncoderKind.Unknown ? L10n.T(vendorKey) : null;
        string full = vendor != null
            ? string.Format(L10n.T("Phone.StreamEncoderVendorFormat"), vendor, kindText, name)
            : string.Format(L10n.T("Phone.StreamEncoderFormat"), kindText, name);
        string? compactLabel = compact != null
            ? (vendor != null ? $"{compact} · {vendor}" : compact)
            : (vendor != null ? $"{vendor} · {kindText}" : null);
        return (full, compactLabel);
    }

    internal static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
#endif
