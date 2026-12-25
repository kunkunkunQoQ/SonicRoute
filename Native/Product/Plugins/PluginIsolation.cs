using SonicRoute.AndroidAudio;
using SonicRoute.Native.Product;

#if !SONICROUTE_PHONE
namespace SonicRoute.AndroidAudio
{
    // Only the local WASAPI lease contract is needed in Lite.
    internal interface IPcProcessSilenceLease : IDisposable
    {
        void Release(bool restorePreviousEndpoint);
        CancellationToken Invalidated => CancellationToken.None;
    }
}
#endif

namespace SonicRoute
{
    internal static partial class LocalAppOutputMirrors
    {
        internal static Task PrunePluginsAsync() =>
            PruneAsync(static (_, sink) => sink.Player is PluginSink { Online: false });

        internal static Task SetPluginOnlyAsync(int pid, string[] outputs) =>
            SetOutputsAsync(pid, outputs, phoneOnly: true, allowSpeakerMute: false, default);

        private static Route? FindEffectiveRoute(int pid)
        {
            if (Routes.TryGetValue(pid, out var direct)) return direct;
            if (pid > 0 && !Routes.IsEmpty)
                foreach (var pair in Routes)
                    if (AudioProcessTree.DescendsFrom(pid, pair.Key)) return pair.Value;
            return null;
        }

        internal static bool PluginOnly(int pid) => FindEffectiveRoute(pid) is { PhoneOnly: true } route
            && route.Sinks.Any(s => s.Player is PluginSink { Online: true });

        internal static string? LogicalPrimary(int pid) => FindEffectiveRoute(pid) is { PluginPrimary: { } primary } route
            && route.GetSink(primary) is { Player: PluginSink { Online: true } } ? primary : null;

        internal static void SetLogicalPrimary(int pid, string preferred)
        {
            if (FindEffectiveRoute(pid) is { } route)
                route.PluginPrimary = PluginHost.IsSink(preferred) ? preferred : null;
        }

        private sealed partial class Route
        {
            internal volatile string? PluginPrimary;
            private IPcProcessSilenceLease? _silence;
            private CancellationTokenRegistration _invalidated;
            internal bool PhoneOnly => Volatile.Read(ref _silence) != null;
            internal bool MutedSpeaker { get; private set; }

            partial void UpdateIsolation(bool phoneOnly, bool allowSpeakerMute)
            {
                if (!phoneOnly) { ReleaseIsolation(); return; }
                if (PhoneOnly) return;
                var lease = PhoneMirrorIsolation.Acquire(ProcessId, allowSpeakerMute, out bool muteSpeaker);
                if (lease == null) throw new IOException(L10n.T(allowSpeakerMute ? "Phone.AppKeptOutput" : "Plugin.Isolation"));
                try
                {
                    _invalidated = lease.Invalidated.Register(() => _ = PruneAsync((route, _) => route == this && _silence == lease));
                    lease.Invalidated.ThrowIfCancellationRequested();
                    MutedSpeaker = muteSpeaker;
                    Volatile.Write(ref _silence, lease);
                }
                catch { _invalidated.Dispose(); lease.Dispose(); throw; }
            }

            partial void ReleaseIsolation()
            {
                if (!PhoneOnly) return;
                _invalidated.Dispose();
                Interlocked.Exchange(ref _silence, null)?.Dispose();
                MutedSpeaker = false;
            }
        }
    }
}
