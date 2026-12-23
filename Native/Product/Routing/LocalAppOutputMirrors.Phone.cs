#if SONICROUTE_PHONE
using SonicRoute.Native.Product;
using System.IO;
using System.Runtime.InteropServices;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute;

internal static partial class LocalAppOutputMirrors
{
    internal static bool HasPhoneOutputs => Routes.Values.Any(route => route.Sinks.Any(sink => sink.Pcm != null));

    internal static bool HasPhoneOutput(Func<AndroidDevice, bool> matches) =>
        Routes.Values.Any(route => route.Sinks.Any(sink => sink.Player is AndroidPhonePcmPlayer phone && matches(phone.Device)));

    internal static string? GetExclusivePhone(int pid, out bool mutedSpeaker)
    {
        mutedSpeaker = false;
#if SONICROUTE_PLUGINS
        if (!Routes.TryGetValue(pid, out var route) || !route.PhoneOnly || route.Sinks.Any(s => s.Player is PluginSink)) return null;
#else
        if (!Routes.TryGetValue(pid, out var route) || !route.PhoneOnly) return null;
#endif
        mutedSpeaker = route.MutedSpeaker;
        return route.Sinks.FirstOrDefault()?.Id;
    }

    internal static Task SetExclusivePhoneOutputsAsync(int pid, string[] phones, bool allowSpeakerMute)
    {
        if (phones.Length == 0 || phones.Any(id => !AndroidOutputIdentity.IsPhoneOutput(id)))
            throw new ArgumentException(L10n.T("Phone.Err.InvalidPhoneOutputDevice"));
        return SetOutputsAsync(pid, phones, phoneOnly: true, allowSpeakerMute, default);
    }

    internal static Task PhoneRemovedAsync(AndroidDevice device, bool recover = false) =>
        PruneAsync((_, sink) => sink.Player is AndroidPhonePcmPlayer phone && AndroidDeviceIdentity.Matches(device, phone.Device)
            && (!recover || PcRoutingApi.Phones?.ExistingPhone?.Connections.IsCurrent(phone.Device) != true)
            , recover);


    static partial void NotifyPrunedPhoneOutputs(Route route, Sink[] previous, Sink[] retained, bool recover)
    {
        foreach (var sink in previous)
            if (sink.Player is AndroidPhonePcmPlayer phone && !retained.Contains(sink))
                AppPlaybackOutputs.OutputEnded(route.ProcessId, sink.Id, recover && PcRoutingApi.Phones?.ExistingPhone?.Store.IsRemoved(phone.Device) == false);
    }
}
#endif
