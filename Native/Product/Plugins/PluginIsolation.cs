using SonicRoute.Native.Product;

namespace SonicRoute
{
    internal static partial class LocalAppOutputMirrors
    {
        internal static Task PrunePluginsAsync() =>
            PruneAsync(static (_, sink) => sink.Player is PluginSink { Online: false });

        internal static Task SetPluginOnlyAsync(int pid, string[] outputs) =>
            SetOutputsAsync(pid, outputs, phoneOnly: true, allowSpeakerMute: false, default);

        internal static bool PluginOnly(int pid) => Routes.TryGetValue(pid, out var route)
            && route.PhoneOnly && route.Sinks.Any(s => s.Player is PluginSink);

        internal static string? LogicalPrimary(int pid) => Routes.TryGetValue(pid, out var route)
            && route.PluginPrimary is { } primary && route.GetSink(primary) != null ? primary : null;

        internal static void SetLogicalPrimary(int pid, string preferred)
        {
            if (Routes.TryGetValue(pid, out var route))
                route.PluginPrimary = PluginHost.IsSink(preferred) ? preferred : null;
        }

        private sealed partial class Route
        {
            internal volatile string? PluginPrimary;
        }
    }
}
