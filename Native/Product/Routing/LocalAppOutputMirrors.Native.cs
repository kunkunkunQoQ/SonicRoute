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
        bool toggleMute = false, int? maximumVolumePercent = null, bool persist = true)
    {
        if (pid <= 0 || string.IsNullOrWhiteSpace(sinkId)) return MirrorGainState.Default;
        lock (CaptureForwardGainPreferences.Gate)
        {
            if (!Routes.TryGetValue(pid, out var route) || route.GetSink(sinkId) is not { } current) return MirrorGainState.Default;
            var next = ReadGain(route, current).WithChange(volumePercent, muted, toggleMute, maximumVolumePercent);
            if (persist && route.GainAppKey is { } appKey && current.GainOutputId is { } stableOutputId)
            {
                CaptureForwardGainPreferences.Save(appKey, stableOutputId, next);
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

    private static MirrorGainState ReadGain(Route route, Sink sink) =>
        LiveMirrorGains.TryGetValue(route.ProcessId, out var gains) && gains.TryGetValue(sink.Id, out var state)
            ? state : CaptureForwardGainPreferences.Read(route.GainAppKey, sink.GainOutputId);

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

        internal Sink? GetSink(string id)
        {
            string normalized = CaptureForwardGainPreferences.NormalizeOutputId(id);
            foreach (var sink in Sinks)
                if (Ids.Equals(sink.Id, normalized)) return sink;
            return null;
        }

        internal MirrorStatus Snapshot() => _measurement.Snapshot(ProcessId, Sinks.Select(s => s.DesktopPlayer?.Status()).OfType<MirrorSinkStatus>().ToArray());

        private Sink[] PublishSinks(Sink[] next, bool register)
        {
            if (register) GainAppKey = PlaybackAppIdentity.Read(ProcessId)?.Key;
            // Keep gain edits and publication of the players in the same critical section.
            lock (CaptureForwardGainPreferences.Gate)
            {
                foreach (var sink in next) ApplyGainToSink(sink, ReadGain(this, sink));
                var previous = Interlocked.Exchange(ref _sinks, next);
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
                foreach (var sink in Sinks)
                    if (sink.DesktopPlayer is { EndpointId: { Length: > 0 } id })
                        set.Add(id);
                return set;
            }
            using var sharedResampler = new SharedRateResampler();
            void Deliver(CapturedPcm pcm)
            {
                bool measure = _measurement.Enabled;
                long before = measure ? Stopwatch.GetTimestamp() : 0;
                long allocations = measure ? GC.GetAllocatedBytesForCurrentThread() : 0;
                var outputs = Sinks;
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
                    if (sharedRate != 0) sharedPkt = sharedResampler.TryProcess(sharedRate, pcm);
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
#if SONICROUTE_PHONE
                if (phoneScratch != null) ArrayPool<float>.Shared.Return(phoneScratch);
#endif
            }
        }, _stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

#if SONICROUTE_PHONE
        private static void PushToPhones(Sink[] outputs, CapturedPcm pcm, ref float[]? scratch)
        {
            bool hasPhone = false;
            foreach (var sink in outputs) hasPhone |= sink.Pcm != null;
            if (!hasPhone) return;
            var samples = MemoryMarshal.Cast<byte, short>(pcm.Bytes.Span);
            if (scratch == null || scratch.Length < samples.Length)
            {
                if (scratch != null) ArrayPool<float>.Shared.Return(scratch);
                scratch = ArrayPool<float>.Shared.Rent(samples.Length);
            }
            var floats = scratch.AsSpan(0, samples.Length);
            for (int i = 0; i < samples.Length; i++) floats[i] = samples[i] * (1f / 32768);
            var metrics = pcm.Silent ? (0, 0f) : AndroidPcmSource.Measure(floats);
            foreach (var sink in outputs) sink.Pcm?.WriteMeasured(floats, metrics);
        }
#endif
    }
}
