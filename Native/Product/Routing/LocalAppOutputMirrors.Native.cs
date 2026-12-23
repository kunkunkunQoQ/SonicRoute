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

    internal static void ObserveSessionPeak(int pid, float peak)
    {
        if (pid > 0 && Routes.TryGetValue(pid, out var route))
            route.ObserveExternalSessionPeak(peak);
    }

    internal static IEnumerable<int> ActiveRouteProcessIds() => Routes.Keys;

    private static MirrorGainState ReadGain(Route route, Sink sink) =>
        PcRoutingApi.Groups?.ForwardGain(route.GainAppKey, sink.GainOutputId) ??
        (LiveMirrorGains.TryGetValue(route.ProcessId, out var gains) && gains.TryGetValue(sink.Id, out var state)
            ? state : CaptureForwardGainPreferences.Read(route.GainAppKey, sink.GainOutputId));

    private static void ApplyGainToSink(Sink sink, MirrorGainState state)
    {
        if (sink.DesktopPlayer is { } desktop)
            desktop.SetGain(state.VolumePercent, state.Muted);
#if SONICROUTE_PLUGINS
        else if (sink.Player is PluginSink plugin) plugin.Gain = state.Muted ? 0 : state.VolumePercent / 100f;
#endif
#if SONICROUTE_PHONE
        else if (sink.Pcm is { } pcm)
            pcm.MirrorGain = state.Muted ? 0f : state.VolumePercent / 100f;
#endif
    }

    private sealed partial class Route
    {
        private readonly MirrorMeasurement _measurement = new();
        private readonly AppCaptureController _captureController = new();
        private readonly object _drmGate = new();
        private DrmSilenceDetector _drmDetector;
        private long _lastDrmProbeMs;
        private int _drmProbeInFlight;
        internal string? GainAppKey { get; private set; }
#if SONICROUTE_PLUGINS
        private string? _dspKey;
#endif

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
#if SONICROUTE_PLUGINS
            _dspKey = AudioGroup.StableKey(GainAppKey);
#endif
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
            lock (_drmGate) _drmDetector.Reset();
            AudioDiagnostics.ClearRouteDiagnostics(ProcessId);
#if SONICROUTE_PLUGINS
            PluginHost.ReleaseDspStream((uint)ProcessId);
            foreach (var sink in Sinks) PluginHost.ReleaseDspStream((uint)HashCode.Combine(ProcessId, sink.Id));
#endif
        }

        internal void ObserveExternalSessionPeak(float peak)
        {
            if (Sinks.Length == 0) return;
            ApplyDrmPeakSample(peak, peak >= DrmSilenceDetector.ActivePeakThreshold);
        }

        private void ApplyDrmPeakSample(float peak, bool activeUnmuted)
        {
            bool changed;
            bool detected;
            lock (_drmGate)
            {
                changed = _drmDetector.EvaluateSessionPeak(Environment.TickCount64, peak, activeUnmuted);
                detected = _drmDetector.Detected;
            }
            if (!changed) return;
            if (detected) AudioDiagnostics.ReportProcessFlag(ProcessId, AudioDiagnosticFlags.LoopbackSilentOrDrm);
            else AudioDiagnostics.ClearProcessFlag(ProcessId, AudioDiagnosticFlags.LoopbackSilentOrDrm);
        }

        private void TrackLoopbackSilenceForDrm(bool silent, int sinkCount)
        {
            long nowMs = Environment.TickCount64;
            bool cleared = false;
            long silentMs = 0;
            lock (_drmGate)
            {
                cleared = _drmDetector.ObservePacket(nowMs, silent);
                if (silent && sinkCount > 0) silentMs = _drmDetector.ContinuousSilentMs(nowMs);
            }
            if (cleared)
                AudioDiagnostics.ClearProcessFlag(ProcessId, AudioDiagnosticFlags.LoopbackSilentOrDrm);

            if (!silent || sinkCount == 0 || silentMs < DrmSilenceDetector.MinSustainedSilentMs)
                return;

            long lastProbe = Volatile.Read(ref _lastDrmProbeMs);
            if (nowMs - lastProbe < 1500) return;
            if (Interlocked.CompareExchange(ref _drmProbeInFlight, 1, 0) != 0) return;
            Volatile.Write(ref _lastDrmProbeMs, nowMs);

            ThreadPool.UnsafeQueueUserWorkItem(static route =>
            {
                try
                {
                    if (route._stop.IsCancellationRequested || route.Sinks.Length == 0) return;
                    var (peak, active) = ProductAudio.ReadSingleProcessActivePeak(route.ProcessId);
                    route.ApplyDrmPeakSample(peak, active);
                }
                catch (Exception ex)
                {
                    SonicRoute.Core.ExceptionDiagnostics.RecordRateLimited("DrmDetector.PeakProbe", ex);
                }
                finally
                {
                    Volatile.Write(ref route._drmProbeInFlight, 0);
                }
            }, this, preferLocal: false);
        }

        private Task CaptureNativeAsync(Action started) => Task.Factory.StartNew(() =>
        {
            bool ready = false;
            Func<long> readDiscontinuities = static () => 0;
            HashSet<string> ActiveDesktopSinkIds()
            {
                var set = new HashSet<string>(Ids);
                foreach (var sink in Delivery)
                    if (sink.DesktopPlayer is { EndpointId: { Length: > 0 } id })
                        set.Add(id);
                return set;
            }
            SharedRateResampler? sharedResampler = null;
#if SONICROUTE_PLUGINS
            CapturedPcmPool? branch = null;
            void PushDesktop(Sink[] outputs, CapturedPcm pcm, PluginDsp[]? effects, string? group)
#else
            void PushDesktop(Sink[] outputs, CapturedPcm pcm)
#endif
            {
                // No alias, group delay or shared rate to resolve for a single local sink.
                // Muted sinks (gain == 0) still need to consume packets to stay on the clock.
                if (outputs.Length <= 1)
                {
                    if (outputs.Length == 1 &&
                        outputs[0].DesktopPlayer is { EndpointId.Length: > 0, DeliveryGain: >= 0 } only)
                    {
#if SONICROUTE_PLUGINS
                        var packet = PluginEffects.Apply(effects, _dspKey, group, outputs[0].Id, (uint)HashCode.Combine(ProcessId, outputs[0].Id), pcm, ref branch);
                        only.Write(packet);
                        if (packet != pcm) packet.Release();
#else
                        only.Write(pcm);
#endif
                    }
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
                        desktopLeads[desktopCount] = outputs[winner].DesktopPlayer!.DeviceLeadAt(pcm.Timing.Arrival)
#if SONICROUTE_PLUGINS
                            + PluginEffects.Delay(effects, _dspKey, group, outputs[winner].Id)
#endif
                            ;
                        desktopCount++;
                    }
                }

                // Multi-sink resampling reuse: only runs if >= 2 desktop sinks share the same non-48k rate
                // and currently accept nominal-rate resampled frames (zero overhead otherwise).
                SharedResampledPcm? sharedPkt = null;
                int sharedRate = 0;
#if SONICROUTE_PLUGINS
                if (desktopCount >= 2 && effects is not { Length: > 0 })
#else
                if (desktopCount >= 2)
#endif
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
#if SONICROUTE_PLUGINS
                        string id = outputs[desktopIndices[i]].Id;
                        var packet = PluginEffects.Apply(effects, _dspKey, group, id, (uint)HashCode.Combine(ProcessId, id), pcm, ref branch);
                        sink.Write(packet, Math.Max(0, targetLead - PluginEffects.Delay(effects, _dspKey, group, id)), sharedForSink);
                        if (packet != pcm) packet.Release();
#else
                        sink.Write(pcm, targetLead, sharedForSink);
#endif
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
                TrackLoopbackSilenceForDrm(pcm.Silent, outputs.Length);
#if SONICROUTE_PLUGINS
                var plugins = PluginHost.Current;
                var effects = plugins?.Effects;
                string? group = effects is { Length: > 0 } ? PcRoutingApi.Groups?.EffectGroup(_dspKey) : null;
                if (plugins != null)
                {
                    ulong dryMask = 0;
                    for (int i = 0; i < outputs.Length; i++)
                        if (outputs[i].Player is PluginSink { Dry: true } direct)
                        {
                            if (i < 64) dryMask |= 1UL << i;
                            direct.Write(pcm);
                        }
                    PluginEffects.Apply(effects, _dspKey, group, null, (uint)ProcessId, pcm, ref branch);
                    for (int i = 0; i < outputs.Length; i++)
                    {
                        if (i < 64 && (dryMask & (1UL << i)) != 0) continue;
                        if (outputs[i].Player is not PluginSink target) continue;
                        var packet = PluginEffects.Apply(effects, _dspKey, group, outputs[i].Id, (uint)HashCode.Combine(ProcessId, outputs[i].Id), pcm, ref branch);
                        target.Write(packet);
                        if (packet != pcm) packet.Release();
                    }
                }
                PushDesktop(outputs, pcm, effects, group);
#if SONICROUTE_PHONE
                PushToPhones(outputs, pcm, effects, group, ref branch);
                PushWindows(pcm);
#endif
#else
                PushDesktop(outputs, pcm);
#if SONICROUTE_PHONE
                PushToPhones(outputs, pcm);
                PushWindows(pcm);
#endif
#endif
                if (measure)
                    _measurement.Record(before, Stopwatch.GetTimestamp(), pcm.Frames, readDiscontinuities(),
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
            }
        }, _stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

#if SONICROUTE_PHONE
#if SONICROUTE_PLUGINS
        private void PushToPhones(Sink[] outputs, CapturedPcm pcm, PluginDsp[]? effects, string? group, ref CapturedPcmPool? branch)
        {
            int first = 0;
            while (first < outputs.Length && outputs[first].Pcm == null) first++;
            if (first == outputs.Length) return;
            var floats = pcm.Span;
            var metrics = pcm.Silent ? (0, 0f) : AndroidPcmSource.Measure(floats);
            for (int i = first; i < outputs.Length; i++)
            {
                if (outputs[i].Pcm is not { } phone) continue;
                var audio = PluginEffects.Apply(effects, _dspKey, group, outputs[i].Id, (uint)HashCode.Combine(ProcessId, outputs[i].Id), pcm, ref branch);
                if (audio == pcm) phone.WriteMeasured(floats, metrics);
                else
                {
                    try { phone.WriteMeasured(audio.Span, AndroidPcmSource.Measure(audio.Span)); }
                    finally { audio.Release(); }
                }
            }
        }
#else
        private void PushToPhones(Sink[] outputs, CapturedPcm pcm)
        {
            int first = 0;
            while (first < outputs.Length && outputs[first].Pcm == null) first++;
            if (first == outputs.Length) return;
            var floats = pcm.Span;
            var metrics = pcm.Silent ? (0, 0f) : AndroidPcmSource.Measure(floats);
            for (int i = first; i < outputs.Length; i++)
                if (outputs[i].Pcm is { } phone) phone.WriteMeasured(floats, metrics);
        }
#endif
#endif
    }
}
