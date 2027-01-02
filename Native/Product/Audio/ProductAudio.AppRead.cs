using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed partial class ProductAudio
{
    // Only the duration of a catalog walk is shared. The one-second metadata
    // cache never owns levels, session interfaces, or negative playback results.
    private AppRead? _readingApps;
    private long _volumeRevision;

    internal readonly record struct PlaybackLevel(int Percent, bool Muted, int Count);

    internal sealed class AppRead
    {
        private readonly AppConfig? _panel;
        private readonly HashSet<int>? _render;
        private Dictionary<int, PlaybackLevel>? _levels;
        private AudioTopologyService.Snapshot _outputs, _inputs;
        private long _sessions, _volumes;
        private bool _levelFailure;
        private IReadOnlyCollection<AudioAppInfo>? _published;

        internal AppRead(AppConfig? panel = null) => _panel = panel?.HiddenPanelApps.Count > 0 ? panel : null;
        internal AppRead(HashSet<int> render) => _render = render;

        internal void Begin(ProductAudio audio)
        {
            _sessions = AudioTopologyService.SessionRevision;
            _volumes = Interlocked.Read(ref audio._volumeRevision);
            if (_render == null) _levels = [];
        }

        internal void RecordDevices(Flow flow, AudioTopologyService.Snapshot devices)
        {
            if (flow == Flow.Render) _outputs = devices;
            else _inputs = devices;
        }

        internal Endpoint[] Devices(Flow flow)
        {
            var snapshot = flow == Flow.Render ? _outputs : _inputs;
            return snapshot.Current ? snapshot.Items : ProductAudio.Devices(flow);
        }

        internal void Playback(int pid, Com control, string? name)
        {
            if (_render != null) { _render.Add(pid); return; }
            if (_panel != null && name != null && _panel.HiddenPanelApps.Contains(name, StringComparer.OrdinalIgnoreCase))
                return;
            if (_levels!.TryGetValue(pid, out var first))
            {
                // The primary is the first instance, even when a later one is active.
                _levels[pid] = first with { Count = first.Count + 1 };
                return;
            }
            try
            {
                using var volume = control.Query(Endpoints.SimpleVolume);
                var (level, muted) = Endpoints.ReadVolume(volume, false);
                _levels.Add(pid, new((int)Math.Round(level * 100), muted, 1));
            }
            catch (COMException)
            {
                // Plugin JSON accepts the first readable sibling. A view must
                // instead retry through its normal group-aware volume path.
                _levelFailure = true;
            }
        }

        internal void Publish(IReadOnlyCollection<AudioAppInfo> apps) => _published = apps;

        private bool Current(ProductAudio audio) =>
            _published != null && !Volatile.Read(ref audio._disposed) && _outputs.Current && _inputs.Current &&
            _sessions == AudioTopologyService.SessionRevision && _volumes == Interlocked.Read(ref audio._volumeRevision);

        // Called under _catalogGate after the producer has finished. A filtered
        // panel cannot supply levels to an unfiltered view or a plugin.
        internal void Join(ProductAudio audio, AppRead other, IReadOnlyCollection<AudioAppInfo> apps)
        {
            if (!ReferenceEquals(other._published, apps) || !other.Current(audio)) return;
            _outputs = other._outputs;
            _inputs = other._inputs;
            if (other._panel != null || other._levels == null) return;
            _published = apps;
            _sessions = other._sessions;
            _volumes = other._volumes;
            _levels = other._levels;
            _levelFailure = other._levelFailure;
        }

        internal IReadOnlyDictionary<int, PlaybackLevel>? ViewLevels(ProductAudio audio) =>
            !_levelFailure && Current(audio) ? _levels : null;

        internal IReadOnlyDictionary<int, PlaybackLevel> PluginLevels(ProductAudio audio)
        {
            if (_panel == null && Current(audio) && _levels != null) return _levels;
            // A catalog hit still needs current levels. Never merge a partial
            // walk into a retry or modify a dictionary borrowed by another view.
            var live = new AppRead { _levels = [] };
            using var apartment = new MtaScope();
            using var devices = new Endpoints();
            VisitAll(devices, Flow.Render, (pid, state, control) =>
            {
                if (state != 2 && pid is > 0 and <= int.MaxValue) live.Playback((int)pid, control, null);
            });
            return live._levels;
        }
    }
}
