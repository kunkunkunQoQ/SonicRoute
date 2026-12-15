using System.Diagnostics;
using System.Buffers;
using System.Runtime.InteropServices;
using SonicRoute.Native.Audio;
using SonicRoute.AndroidAudio;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;

namespace SonicRoute;

internal static partial class LocalAppOutputMirrors
{
    private static readonly Dictionary<int, Dictionary<string, MirrorGainState>> LiveMirrorGains = new();

    private static Route? _openingDesktop; // Guarded by GainPreferences.Gate; never returned by Status.

    internal static MirrorStatus Status(int pid) => Routes.TryGetValue(pid, out var route)
        ? route.Snapshot() : new(pid,false,false,0,0,0,null,null,null,null,[]);

    internal static bool HasSink(int pid, string sinkId) =>
        Routes.TryGetValue(pid, out var route) && route.GetSink(sinkId) != null;

    internal static MirrorGainState GetSinkGain(int pid, string sinkId)
    {
        if (pid <= 0 || string.IsNullOrWhiteSpace(sinkId)) return MirrorGainState.Default;
        lock (CaptureForwardGainPreferences.Gate)
        {
            if (!Routes.TryGetValue(pid, out var route) || route.GetSink(sinkId) is not { } sink) return MirrorGainState.Default;
            return ReadGain(route, sink);
        }
    }

    internal static MirrorGainState SetSinkGain(int pid, string sinkId, int? volumePercent = null, bool? muted = null,
        bool toggleMute = false, int? maximumVolumePercent = null, bool persist = true, VolumeDrag? drag = null)
    {
        if (pid <= 0 || string.IsNullOrWhiteSpace(sinkId)) return MirrorGainState.Default;
        lock (CaptureForwardGainPreferences.Gate)
        {
            if (!Routes.TryGetValue(pid, out var route))
            {
                if (_openingDesktop is not { } opening || opening.ProcessId != pid) return MirrorGainState.Default;
                route = opening;
                persist = false; // An uncommitted player may only receive live changes.
            }
            if (route.GetSink(sinkId, delivery: true) is not { } current) return MirrorGainState.Default;
            var next = ReadGain(route, current).WithChange(volumePercent, muted, toggleMute, maximumVolumePercent);
            if (persist && route.GainAppKey is { } appKey && current.GainOutputId is { } stableOutputId)
            {
                CaptureForwardGainPreferences.Save(appKey, stableOutputId, next, drag);
                foreach (var entry in Routes)
                {
                    var active = entry.Value;
                    if (!Ids.Equals(active.GainAppKey, appKey)) continue;
                    foreach (var sink in active.Sinks)
                    {
                        if (!Ids.Equals(sink.GainOutputId, stableOutputId)) continue;
                        if (LiveMirrorGains.TryGetValue(active.ProcessId, out var gains))
                        {
                            gains.Remove(sink.Id);
                            if (gains.Count == 0) LiveMirrorGains.Remove(active.ProcessId);
                        }
                        ApplyGainToSink(sink, next);
                    }
                }
            }
            else
            {
                if (!LiveMirrorGains.TryGetValue(pid, out var gains)) LiveMirrorGains.Add(pid, gains = new(Ids));
                gains[current.Id] = next;
                ApplyGainToSink(current, next);
            }
            return next;
        }
    }

    internal static void RefreshGroupGains(int pid)
    {
        lock (CaptureForwardGainPreferences.Gate)
            if (Routes.TryGetValue(pid, out var route))
                foreach (var sink in route.Sinks) ApplyGainToSink(sink, ReadGain(route, sink));
    }

    private static MirrorGainState ReadGain(Route route, Sink sink) =>
        PcRoutingApi.Groups?.ForwardGain(route.GainAppKey, sink.GainOutputId) ??
        (LiveMirrorGains.TryGetValue(route.ProcessId, out var gains) && gains.TryGetValue(sink.Id, out var state)
            ? state : CaptureForwardGainPreferences.Read(route.GainAppKey, sink.GainOutputId));

    private static void ApplyGainToSink(Sink sink, MirrorGainState state)
    {
        if (sink.DesktopPlayer is { } desktop)
            desktop.SetGain(state.VolumePercent, state.Muted);
#if SONICROUTE_PHONE
        else if (sink.Pcm is { } pcm)
            pcm.MirrorGain = state.Muted ? 0f : state.VolumePercent / 100f;
#endif
    }

    private sealed partial class Route
    {
        private readonly MirrorMeasurement _measurement = new();
        private readonly AppCaptureController _captureController = new();
        internal string? GainAppKey { get; private set; }

        // Changes admits one transaction. Never publish a pending sink via
        // Routes / Sinks, nor expose it to a different app with shared gain state.
        private Sink[] _delivery = [];
        internal Sink[] Delivery => Volatile.Read(ref _delivery);

        private void OfferFirst(Sink sink, PlaybackAppIdentity authorized, CancellationToken token, Task other)
        {
            if (string.IsNullOrWhiteSpace(authorized.Key) || sink.GainOutputId == null ||
                sink.DesktopPlayer is not { Failure: null } player ||
                !Ids.Equals(player.EndpointId, sink.Id) || !Ids.Equals(sink.GainOutputId, sink.Id)) return;
            if (HasExited || PlaybackAppIdentity.Read(ProcessId) != authorized)
                throw new IOException(L10n.T("Tray.AppUnavailable"));
            lock (CaptureForwardGainPreferences.Gate)
            {
                token.ThrowIfCancellationRequested();
                if (Capture.IsCompleted || _openingDesktop != null || Routes.ContainsKey(ProcessId) ||
                    Routes.Values.Any(other => Ids.Equals(other.GainAppKey, authorized.Key))) return;
                GainAppKey = authorized.Key;
                ApplyGainToSink(sink, ReadGain(this, sink));
                // Config loading can block. Revalidate after applying the gain.
                if (other.IsCompleted || player.Failure != null || !Ids.Equals(player.EndpointId, sink.Id)) return;
                if (HasExited || PlaybackAppIdentity.Read(ProcessId) != authorized || Capture.IsCompleted)
                    throw new IOException(L10n.T("Tray.AppUnavailable"));
                token.ThrowIfCancellationRequested();
                _openingDesktop = this;
                Volatile.Write(ref _delivery, [sink]);
            }
        }

        private void RevokeFirst()
        {
            lock (CaptureForwardGainPreferences.Gate)
            {
                if (_openingDesktop != this) return;
                _openingDesktop = null;
                LiveMirrorGains.Remove(ProcessId);
                foreach (var sink in Interlocked.Exchange(ref _delivery, []))
                    sink.DesktopPlayer!.RequestStop();
            }
        }

        internal Sink? GetSink(string id, bool delivery = false)
        {
            string normalized = CaptureForwardGainPreferences.NormalizeOutputId(id);
            foreach (var sink in delivery ? Delivery : Sinks)
                if (Ids.Equals(sink.Id, normalized)) return sink;
            return null;
        }

        internal MirrorStatus Snapshot() => _measurement.Snapshot(ProcessId, Sinks.Select(s => s.DesktopPlayer?.Status()).OfType<MirrorSinkStatus>().ToArray());

        private Sink[] PublishSinks(Sink[] next, bool register, PlaybackAppIdentity? authorized, CancellationToken token)
        {
            if (register) GainAppKey = authorized?.Key ?? PlaybackAppIdentity.Read(ProcessId)?.Key;
            // Keep gain edits and publication of the players in the same critical section.
            lock (CaptureForwardGainPreferences.Gate)
            {
                foreach (var sink in next) ApplyGainToSink(sink, ReadGain(this, sink));
                if (authorized is { } grant)
                {
                    if (HasExited || PlaybackAppIdentity.Read(ProcessId) != grant || Capture.IsCompleted ||
                        next.Any(s => s.DesktopPlayer is not { Failure: null } p || !Ids.Equals(p.EndpointId, s.Id)))
                        throw new IOException(L10n.T("Tray.AppUnavailable"));
                    token.ThrowIfCancellationRequested();
                }
                var previous = Interlocked.Exchange(ref _sinks, next);
                Volatile.Write(ref _delivery, next);
                if (_openingDesktop == this) _openingDesktop = null;
                if (register) Routes[ProcessId] = this;
                _captureController.NotifySinksChanged();
                return previous;
            }
        }

        partial void OnRouteStopped()
        {
            lock (CaptureForwardGainPreferences.Gate) LiveMirrorGains.Remove(ProcessId);
        }

        private Task CaptureNativeAsync(Action started) => Task.Factory.StartNew(() =>
        {
            bool ready = false;
            Func<long> readDiscontinuities = static () => 0;
#if SONICROUTE_PHONE
            float[]? phoneScratch = null;
#endif
            HashSet<string> ActiveDesktopSinkIds()
            {
                var set = new HashSet<string>(Ids);
                foreach (var sink in Delivery)
                    if (sink.DesktopPlayer is { EndpointId: { Length: > 0 } id })
                        set.Add(id);
                return set;
            }
            SharedRateResampler? sharedResampler = null;
            void PushDesktop(Sink[] outputs, CapturedPcm pcm)
            {
                // No alias, group delay or shared rate to resolve for a single local sink.
                // Muted sinks (gain == 0) still need to consume packets to stay on the clock.
                if (outputs.Length <= 1)
                {
                    if (outputs.Length == 1 &&
                        outputs[0].DesktopPlayer is { EndpointId.Length: > 0, DeliveryGain: >= 0 } only)
                        only.Write(pcm);
                    return;
                }
                int desktopCount = 0;
                Span<int> desktopIndices = outputs.Length <= 16 ? stackalloc int[outputs.Length] : new int[outputs.Length];
                Span<int> desktopLeads = outputs.Length <= 16 ? stackalloc int[outputs.Length] : new int[outputs.Length];
                for (int i = 0; i < outputs.Length; i++)
                {
                    int winner = MirrorAliasPolicy.Winner(outputs, i,
                        static s => s.DesktopPlayer?.EndpointId, static s => s.DesktopPlayer?.DeliveryGain ?? -1);
                    if (winner >= 0)
                    {
                        desktopIndices[desktopCount] = winner;
                        desktopLeads[desktopCount] = outputs[winner].DesktopPlayer!.DeviceLeadAt(pcm.Timing.Arrival);
                        desktopCount++;
                    }
                }

                // Multi-sink resampling reuse: only runs if >= 2 desktop sinks share the same non-48k rate
                // and currently accept nominal-rate resampled frames (zero overhead otherwise).
                SharedResampledPcm? sharedPkt = null;
                int sharedRate = 0;
                if (desktopCount >= 2)
                {
                    for (int i = 0; i < desktopCount && sharedRate == 0; i++)
                    {
                        var p = outputs[desktopIndices[i]].DesktopPlayer!;
                        int r = p.OutputSampleRate;
                        if (r == CapturedPcm.SampleRate || r <= 0 || !p.AcceptsSharedResample) continue;
                        for (int j = i + 1; j < desktopCount; j++)
                        {
                            var q = outputs[desktopIndices[j]].DesktopPlayer!;
                            if (q.OutputSampleRate == r && q.AcceptsSharedResample) { sharedRate = r; break; }
                        }
                    }
                    if (sharedRate != 0)
                        sharedPkt = (sharedResampler ??= new SharedRateResampler()).TryProcess(sharedRate, pcm);
                }

                try
                {
                    var activeLeads = desktopLeads[..desktopCount];
                    for (int i = 0; i < desktopCount; i++)
                    {
                        var sink = outputs[desktopIndices[i]].DesktopPlayer!;
                        int targetLead = MirrorSyncPlanner.TargetLeadFor(activeLeads, i);
                        var sharedForSink = sharedPkt != null && sink.OutputSampleRate == sharedRate && sink.AcceptsSharedResample
                            ? sharedPkt : null;
                        sink.Write(pcm, targetLead, sharedForSink);
                    }
                }
                finally { sharedPkt?.Release(); }
            }
            void Deliver(CapturedPcm pcm)
            {
                bool measure = _measurement.Enabled;
                long before = measure ? Stopwatch.GetTimestamp() : 0;
                long allocations = measure ? GC.GetAllocatedBytesForCurrentThread() : 0;
                var outputs = Delivery;
                PushDesktop(outputs, pcm);
#if SONICROUTE_PHONE
                PushToPhones(outputs, pcm, ref phoneScratch);
                PushWindows(pcm);
#endif
                if (measure)
                    _measurement.Record(before, Stopwatch.GetTimestamp(), pcm.Bytes.Length, readDiscontinuities(),
                        GC.GetAllocatedBytesForCurrentThread() - allocations);
            }
            try
            {
                string sessionSuffix = "%b{" + ProcessCaptureIdentity.SessionId + "}";
                // Per-app mirroring defaults strictly to Windows Process Loopback to guarantee
                // zero-leakage per-app isolation across async session races, system sounds, and
                // multi-endpoint/cross-process audio. Endpoint mixed capture is opt-in only.
                AppAudioCapture.Run((uint)ProcessId, new Guid(ProcessCaptureIdentity.SessionId), sessionSuffix,
                    pid => AudioProcessTree.ContainsProcess(ProcessId, pid),
                    ActiveDesktopSinkIds, _captureController, _stop.Token, Deliver, (info, getDiscontinuities) =>
                    {
                        readDiscontinuities = getDiscontinuities;
                        if (ready) return;
                        ready = true;
                        _measurement.Started(info.EventDriven);
                        started();
                    }, CaptureIsolationMode.StrictProcessIsolation);
            }
            finally
            {
                sharedResampler?.Dispose();
#if SONICROUTE_PHONE
                if (phoneScratch != null) ArrayPool<float>.Shared.Return(phoneScratch);
#endif
            }
        }, _stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

#if SONICROUTE_PHONE
        private static void PushToPhones(Sink[] outputs, CapturedPcm pcm, ref float[]? scratch)
        {
            int first = 0;
            while (first < outputs.Length && outputs[first].Pcm == null) first++;
            if (first == outputs.Length) return;
            var samples = MemoryMarshal.Cast<byte, short>(pcm.Bytes.Span);
            if (scratch == null || scratch.Length < samples.Length)
            {
                var next = ArrayPool<float>.Shared.Rent(samples.Length);
                if (scratch != null) ArrayPool<float>.Shared.Return(scratch);
                scratch = next;
            }
            var floats = scratch.AsSpan(0, samples.Length);
            if (pcm.Silent) floats.Clear();
            else DesktopMirrorPlayer.ConvertPcm16ToFloat(samples, floats);
            var metrics = pcm.Silent ? (0, 0f) : AndroidPcmSource.Measure(floats);
            for (int i = first; i < outputs.Length; i++) outputs[i].Pcm?.WriteMeasured(floats, metrics);
        }
#endif
    }
}
