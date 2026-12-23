using System.Globalization;
using System.Text.Json;

namespace SonicRoute.AndroidAudio;

/// <summary>Per-phone streaming choices. Applied only when opening a new audio or video connection.</summary>
public sealed record AndroidStreamSettings(string? AudioEncoder = null, int AudioBitRate = 128000,
    string? VideoEncoder = null, int VideoBitRate = 4000000, int MaxFps = 30,
    string? AudioDecoder = null, string? VideoDecoder = null, string? HevcEncoder = null,
    string? AudioLatencyMode = AndroidStreamSettings.LatencyModeBalanced)
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalFields { get; set; }

    public const string ConcentusDecoder = "concentus-opus";
    public const string RawPcmDecoder = ScrcpyAudioProtocol.RawPcmDecoderId;
    public static AndroidStreamSettings Default { get; } = new(AudioDecoder: RawPcmDecoder);
    internal static AndroidStreamSettings AppDefault { get; } = Default with { VideoBitRate = 6_000_000, MaxFps = 60 };
    internal const int AppMinBitRate = 500_000, AppMaxBitRate = 25_000_000, AppCreditMaxBitRate = 12_000_000;
    internal const int AppMinFps = 15;

    internal AndroidStreamSettings ForAppMirror(int maxBitRate, int maxFps) => this with
    {
        VideoBitRate = Math.Clamp(VideoBitRate, AppMinBitRate, maxBitRate),
        MaxFps = Math.Clamp(MaxFps, AppMinFps, maxFps)
    };

    // The App card may show lower limits than the saved ADB or media_v2 preferences.
    internal AndroidStreamSettings WithAppChanges(AndroidStreamSettings shown, AndroidStreamSettings next, bool preset) => this with
    {
        VideoDecoder = next.VideoDecoder,
        AudioLatencyMode = next.AudioLatencyMode,
        VideoBitRate = preset || shown.VideoBitRate != next.VideoBitRate ? next.VideoBitRate : VideoBitRate,
        MaxFps = preset || shown.MaxFps != next.MaxFps ? next.MaxFps : MaxFps
    };

    public const string WindowsVideoDecoder = "windows-h264-d3d11";
    public const string SoftwareVideoDecoder = "windows-h264-software";
    public const string WindowsHevcDecoder = "windows-h265";
    public const string LatencyModeUltraLow = "ultra-low";
    public const string LatencyModeBalanced = "balanced";
    public const string LatencyModeStable = "stable";
    public const int MinAudioBitRate = 16000, MaxAudioBitRate = 512000;
    public const int MinVideoBitRate = 100000, MaxVideoBitRate = 50000000;
    public const int MinVideoFps = 1, MaxVideoFps = 120;

    public AndroidStreamSettings Normalize() => this with
    {
        AudioEncoder = IsEncoderName(AudioEncoder) ? AudioEncoder : null,
        VideoEncoder = IsEncoderName(VideoEncoder) ? VideoEncoder : null,
        HevcEncoder = IsEncoderName(HevcEncoder) ? HevcEncoder : null,
        AudioDecoder = AudioDecoder is ConcentusDecoder or RawPcmDecoder ? AudioDecoder : null,
        VideoDecoder = VideoDecoder is WindowsVideoDecoder or SoftwareVideoDecoder or WindowsHevcDecoder ? VideoDecoder : null,
        AudioBitRate = AudioBitRate is >= MinAudioBitRate and <= MaxAudioBitRate ? AudioBitRate : 128000,
        VideoBitRate = VideoBitRate is >= MinVideoBitRate and <= MaxVideoBitRate ? VideoBitRate : 4000000,
        MaxFps = MaxFps is >= MinVideoFps and <= MaxVideoFps ? MaxFps : 30,
        AudioLatencyMode = AudioLatencyMode is LatencyModeUltraLow or LatencyModeBalanced or LatencyModeStable
            ? AudioLatencyMode
            : LatencyModeBalanced
    };

    public string AudioCodec => AudioDecoder == RawPcmDecoder ? "raw" : "opus";

    public AudioLatencyMode EffectiveAudioLatencyMode => AudioLatencyMode switch
    {
        LatencyModeUltraLow => SonicRoute.AndroidAudio.AudioLatencyMode.UltraLow,
        LatencyModeStable => SonicRoute.AndroidAudio.AudioLatencyMode.Stable,
        _ => SonicRoute.AndroidAudio.AudioLatencyMode.Balanced
    };

    // Encoder names become Android shell arguments as well as desktop ArgumentList
    // values. Keep persisted preferences and device-reported names in the same safe set.
    public static bool IsEncoderName(string? name) => name is { Length: > 0 and <= 128 }
        && name.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-');

    public string AudioOptions()
    {
        var value = Normalize();
        if (value.AudioDecoder == RawPcmDecoder)
            return string.Empty;
        return "audio_bit_rate=" + value.AudioBitRate.ToString(CultureInfo.InvariantCulture)
            + (value.AudioEncoder == null ? "" : " audio_encoder=" + value.AudioEncoder);
    }
}

public enum AndroidEncoderKind { Unknown, Hardware, Software }
public enum AndroidEncoderMedia { Opus, Avc, Hevc }

public readonly record struct AndroidStreamRange(int Minimum, int Maximum);
public readonly record struct AndroidEncoderLimits(AndroidStreamRange? BitRate, AndroidStreamRange? FrameRate);

public sealed record AndroidEncoderCatalog(
    IReadOnlyList<string> Audio,
    IReadOnlyList<string> Video,
    IReadOnlyDictionary<string, AndroidEncoderKind>? Kinds = null,
    IReadOnlyList<string>? Hevc = null)
{
    public IReadOnlyDictionary<(AndroidEncoderMedia Media, string Name), AndroidEncoderLimits>? Limits { get; init; }

    public AndroidStreamRange? FindRange(AndroidEncoderMedia media, string? encoder, bool frameRate = false)
    {
        if (Limits == null) return null;
        AndroidStreamRange? Lookup(string name) =>
            Limits.TryGetValue((media, name), out var limits) ? (frameRate ? limits.FrameRate : limits.BitRate) : null;

        if (encoder != null) return Lookup(encoder);
        var names = media switch
        {
            AndroidEncoderMedia.Opus => Audio,
            AndroidEncoderMedia.Hevc => Hevc,
            _ => Video
        };
        // Automatic can select any offered encoder. Narrow only with complete metadata
        // and keep the envelope of the reported bounds.
        if (names == null || names.Count == 0) return null;
        int minimum = int.MaxValue, maximum = 0;
        foreach (string name in names)
        {
            if (Lookup(name) is not { } range) return null;
            minimum = Math.Min(minimum, range.Minimum);
            maximum = Math.Max(maximum, range.Maximum);
        }
        return new(minimum, maximum);
    }
}
