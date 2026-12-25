using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

[Flags]
internal enum AudioDiagnosticFlags
{
    None = 0,
    DeviceInExclusiveUse = 1 << 0,
    ProtectedProcessFallback = 1 << 1,
    LoopbackSilentOrDrm = 1 << 2,
    ShortPeriodDegraded = 1 << 3,
}

/// <summary>
/// Pure, deterministic state machine for detecting DRM / protected loopback silence
/// while preventing false positives from brief silence, pauses, or fade-outs.
/// </summary>
internal struct DrmSilenceDetector
{
    internal const float ActivePeakThreshold = 0.002f;
    internal const long MinSustainedSilentMs = 2500;
    internal const long MinConfirmationSpacingMs = 800;
    internal const int RequiredConfirmations = 2;

    private long _silentSinceMs;
    private long _lastConfirmSampleMs;
    private int _confirmCount;
    internal bool Detected { get; private set; }

    /// <summary>Called on the capture path when a packet arrives.</summary>
    internal bool ObservePacket(long nowMs, bool silent)
    {
        if (!silent)
        {
            _silentSinceMs = 0;
            _lastConfirmSampleMs = 0;
            _confirmCount = 0;
            bool changed = Detected;
            Detected = false;
            return changed;
        }
        if (_silentSinceMs == 0) _silentSinceMs = nowMs;
        return false;
    }

    internal long ContinuousSilentMs(long nowMs) =>
        _silentSinceMs == 0 || nowMs < _silentSinceMs ? 0 : nowMs - _silentSinceMs;

    /// <summary>
    /// Evaluates a session peak reading against the current sustained loopback silence window.
    /// Returns true if <see cref="Detected"/> changed.
    /// </summary>
    internal bool EvaluateSessionPeak(long nowMs, float sessionPeak, bool hasActiveUnmutedSession)
    {
        if (!hasActiveUnmutedSession || sessionPeak < ActivePeakThreshold)
        {
            _confirmCount = 0;
            _lastConfirmSampleMs = 0;
            bool changed = Detected;
            Detected = false;
            return changed;
        }

        if (ContinuousSilentMs(nowMs) < MinSustainedSilentMs)
            return false;

        if (_lastConfirmSampleMs == 0 || nowMs - _lastConfirmSampleMs >= MinConfirmationSpacingMs)
        {
            _lastConfirmSampleMs = nowMs;
            if (_confirmCount < RequiredConfirmations) _confirmCount++;
        }

        bool next = _confirmCount >= RequiredConfirmations;
        bool flipped = next != Detected;
        Detected = next;
        return flipped;
    }

    internal void Reset()
    {
        _silentSinceMs = 0;
        _lastConfirmSampleMs = 0;
        _confirmCount = 0;
        Detected = false;
    }
}

/// <summary>
/// Event-driven structured diagnostic state registry for audio capture, rendering,
/// and process identity fallback. Zero background threads or polling timers.
/// </summary>
internal static class AudioDiagnostics
{
    internal const int AudclntEDeviceInUse = unchecked((int)0x8889000A);
    internal const int AudclntEExclusiveModeNotAllowed = unchecked((int)0x8889000E);
    private const long ExclusiveFlagTtlSeconds = 120;
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    private sealed class ProcessState
    {
        public readonly object Sync = new();
        public AudioDiagnosticFlags ProcessFlags;
        public int LastHResult;
        public long UpdatedTick;
        public readonly Dictionary<string, SinkState> Sinks = new(Ids);
    }

    private sealed class SinkState
    {
        public AudioDiagnosticFlags Flags;
        public int PeriodStep;
        public int LastHResult;
        public long UpdatedTick;
    }

    private static readonly ConcurrentDictionary<int, ProcessState> Processes = new();
    private static readonly ConcurrentDictionary<string, SinkState> EndpointExclusive = new(Ids);

    internal static event Action? Changed;

    internal static bool IsExclusiveUseHResult(int hr) =>
        hr == AudclntEDeviceInUse || hr == AudclntEExclusiveModeNotAllowed;

    internal static bool IsExclusiveUseError(Exception? error) =>
        error is System.Runtime.InteropServices.COMException com && IsExclusiveUseHResult(com.HResult);

    internal static void ReportProcessFlag(int pid, AudioDiagnosticFlags flag, int hresult = 0)
    {
        if (pid <= 0 || flag == AudioDiagnosticFlags.None) return;
        var state = Processes.GetOrAdd(pid, static _ => new ProcessState());
        bool changed;
        lock (state.Sync)
        {
            var next = state.ProcessFlags | flag;
            changed = next != state.ProcessFlags;
            state.ProcessFlags = next;
            if (hresult != 0) state.LastHResult = hresult;
            state.UpdatedTick = Stopwatch.GetTimestamp();
        }
        if (changed) NotifyChanged();
    }

    internal static void ClearProcessFlag(int pid, AudioDiagnosticFlags flag)
    {
        if (pid <= 0 || flag == AudioDiagnosticFlags.None) return;
        if (!Processes.TryGetValue(pid, out var state)) return;
        bool changed;
        bool empty;
        lock (state.Sync)
        {
            var next = state.ProcessFlags & ~flag;
            changed = next != state.ProcessFlags;
            state.ProcessFlags = next;
            state.UpdatedTick = Stopwatch.GetTimestamp();
            empty = state.ProcessFlags == AudioDiagnosticFlags.None && state.Sinks.Count == 0;
        }
        if (empty) Processes.TryRemove(pid, out _);
        if (changed) NotifyChanged();
    }

    internal static void ReportSinkFlag(int pid, string? endpointId, AudioDiagnosticFlags flag, int hresult = 0, int periodStep = 0)
    {
        if (flag == AudioDiagnosticFlags.None) return;
        long now = Stopwatch.GetTimestamp();
        bool changed = false;

        if ((flag & AudioDiagnosticFlags.DeviceInExclusiveUse) != 0 && !string.IsNullOrWhiteSpace(endpointId))
        {
            var ep = EndpointExclusive.GetOrAdd(endpointId, static _ => new SinkState());
            lock (ep)
            {
                if ((ep.Flags & AudioDiagnosticFlags.DeviceInExclusiveUse) == 0) changed = true;
                ep.Flags |= AudioDiagnosticFlags.DeviceInExclusiveUse;
                ep.LastHResult = hresult;
                ep.UpdatedTick = now;
            }
        }

        if (pid > 0 && !string.IsNullOrWhiteSpace(endpointId))
        {
            var state = Processes.GetOrAdd(pid, static _ => new ProcessState());
            lock (state.Sync)
            {
                if (!state.Sinks.TryGetValue(endpointId, out var sink))
                    state.Sinks[endpointId] = sink = new SinkState();
                var next = sink.Flags | flag;
                if (next != sink.Flags || sink.PeriodStep != periodStep) changed = true;
                sink.Flags = next;
                sink.PeriodStep = periodStep;
                if (hresult != 0) sink.LastHResult = hresult;
                sink.UpdatedTick = now;
                state.UpdatedTick = now;
            }
        }
        else if (pid > 0)
        {
            ReportProcessFlag(pid, flag, hresult);
            return;
        }

        if (changed) NotifyChanged();
    }

    internal static void ClearSinkFlag(int pid, string? endpointId, AudioDiagnosticFlags flag)
    {
        if (flag == AudioDiagnosticFlags.None) return;
        bool changed = false;

        if ((flag & AudioDiagnosticFlags.DeviceInExclusiveUse) != 0 && !string.IsNullOrWhiteSpace(endpointId))
        {
            if (EndpointExclusive.TryRemove(endpointId, out _)) changed = true;
        }

        if (pid > 0 && !string.IsNullOrWhiteSpace(endpointId) && Processes.TryGetValue(pid, out var state))
        {
            bool empty;
            lock (state.Sync)
            {
                if (state.Sinks.TryGetValue(endpointId, out var sink))
                {
                    var next = sink.Flags & ~flag;
                    if (next != sink.Flags) changed = true;
                    sink.Flags = next;
                    if ((flag & AudioDiagnosticFlags.ShortPeriodDegraded) != 0) sink.PeriodStep = 0;
                    if (sink.Flags == AudioDiagnosticFlags.None) state.Sinks.Remove(endpointId);
                }
                empty = state.ProcessFlags == AudioDiagnosticFlags.None && state.Sinks.Count == 0;
            }
            if (empty) Processes.TryRemove(pid, out _);
        }

        if (changed) NotifyChanged();
    }

    internal static void ClearProcess(int pid)
    {
        if (pid <= 0) return;
        if (Processes.TryRemove(pid, out _)) NotifyChanged();
    }

    internal static void ClearRouteDiagnostics(int pid)
    {
        if (pid <= 0 || !Processes.TryGetValue(pid, out var state)) return;
        bool changed;
        bool empty;
        lock (state.Sync)
        {
            var next = state.ProcessFlags & AudioDiagnosticFlags.ProtectedProcessFallback;
            changed = next != state.ProcessFlags || state.Sinks.Count != 0;
            state.ProcessFlags = next;
            state.Sinks.Clear();
            empty = state.ProcessFlags == AudioDiagnosticFlags.None;
        }
        if (empty) Processes.TryRemove(pid, out _);
        if (changed) NotifyChanged();
    }

    internal static void PruneInactiveProcesses(HashSet<int> activePids)
    {
        bool changed = false;
        foreach (int pid in Processes.Keys)
        {
            if (!activePids.Contains(pid) && Processes.TryRemove(pid, out _))
                changed = true;
        }
        if (changed) NotifyChanged();
    }

    internal static AudioDiagnosticFlags GetProcessFlags(int pid)
    {
        if (pid <= 0 || !Processes.TryGetValue(pid, out var state)) return AudioDiagnosticFlags.None;
        long now = Stopwatch.GetTimestamp();
        long ttl = ExclusiveFlagTtlSeconds * Stopwatch.Frequency;
        lock (state.Sync)
        {
            var flags = state.ProcessFlags;
            foreach (var sink in state.Sinks.Values)
            {
                var sf = sink.Flags;
                if ((sf & AudioDiagnosticFlags.DeviceInExclusiveUse) != 0 && now - sink.UpdatedTick > ttl)
                    sf &= ~AudioDiagnosticFlags.DeviceInExclusiveUse;
                flags |= sf;
            }
            return flags;
        }
    }

    internal static AudioDiagnosticFlags GetWireFlags(int pid, string? endpointId, bool isForwardWire)
    {
        var flags = AudioDiagnosticFlags.None;
        long now = Stopwatch.GetTimestamp();
        long ttl = ExclusiveFlagTtlSeconds * Stopwatch.Frequency;

        if (!string.IsNullOrWhiteSpace(endpointId) && EndpointExclusive.TryGetValue(endpointId, out var ep))
        {
            lock (ep)
            {
                if (now - ep.UpdatedTick <= ttl)
                    flags |= ep.Flags & AudioDiagnosticFlags.DeviceInExclusiveUse;
            }
        }

        if (pid > 0 && Processes.TryGetValue(pid, out var state))
        {
            lock (state.Sync)
            {
                if (isForwardWire)
                {
                    flags |= state.ProcessFlags & (AudioDiagnosticFlags.LoopbackSilentOrDrm | AudioDiagnosticFlags.DeviceInExclusiveUse);
                    if (!string.IsNullOrWhiteSpace(endpointId) && state.Sinks.TryGetValue(endpointId, out var sink))
                    {
                        var sf = sink.Flags;
                        if ((sf & AudioDiagnosticFlags.DeviceInExclusiveUse) != 0 && now - sink.UpdatedTick > ttl)
                            sf &= ~AudioDiagnosticFlags.DeviceInExclusiveUse;
                        flags |= sf;
                    }
                }
                else
                {
                    flags |= state.ProcessFlags & AudioDiagnosticFlags.ProtectedProcessFallback;
                }
            }
        }
        return flags;
    }

    internal static bool IsErrorSeverity(AudioDiagnosticFlags flags) =>
        (flags & (AudioDiagnosticFlags.DeviceInExclusiveUse | AudioDiagnosticFlags.LoopbackSilentOrDrm)) != 0;

    internal static string FormatShortBadge(AudioDiagnosticFlags flags)
    {
        if ((flags & AudioDiagnosticFlags.DeviceInExclusiveUse) != 0) return L10n.T("Diag.Badge.Exclusive");
        if ((flags & AudioDiagnosticFlags.LoopbackSilentOrDrm) != 0) return L10n.T("Diag.Badge.Drm");
        if ((flags & AudioDiagnosticFlags.ProtectedProcessFallback) != 0) return L10n.T("Diag.Badge.Ppl");
        if ((flags & AudioDiagnosticFlags.ShortPeriodDegraded) != 0) return L10n.T("Diag.Badge.Latency");
        return "";
    }

    internal static string FormatTooltip(AudioDiagnosticFlags flags)
    {
        if (flags == AudioDiagnosticFlags.None) return "";
        var sb = new StringBuilder();
        void AppendSection(AudioDiagnosticFlags bit, string titleKey, string hintKey)
        {
            if ((flags & bit) == 0) return;
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(L10n.T(titleKey)).Append('\n').Append(L10n.T(hintKey));
        }
        AppendSection(AudioDiagnosticFlags.DeviceInExclusiveUse, "Diag.Exclusive.Title", "Diag.Exclusive.Hint");
        AppendSection(AudioDiagnosticFlags.LoopbackSilentOrDrm, "Diag.Drm.Title", "Diag.Drm.Hint");
        AppendSection(AudioDiagnosticFlags.ProtectedProcessFallback, "Diag.Ppl.Title", "Diag.Ppl.Hint");
        AppendSection(AudioDiagnosticFlags.ShortPeriodDegraded, "Diag.ShortPeriod.Title", "Diag.ShortPeriod.Hint");
        return sb.ToString();
    }

    internal sealed record SinkSnapshot(string EndpointId, string[] Flags, int PeriodStep, int LastHResult);
    internal sealed record ProcessSnapshot(int Pid, string[] Flags, int LastHResult, SinkSnapshot[] Sinks);
    internal sealed record EndpointSnapshot(string EndpointId, string[] Flags, int LastHResult);
    internal sealed record DiagnosticsSnapshot(ProcessSnapshot[] Processes, EndpointSnapshot[] Endpoints);

    internal static DiagnosticsSnapshot Snapshot()
    {
        static string[] FlagNames(AudioDiagnosticFlags flags)
        {
            List<string> list = [];
            if ((flags & AudioDiagnosticFlags.DeviceInExclusiveUse) != 0) list.Add("device_exclusive");
            if ((flags & AudioDiagnosticFlags.ProtectedProcessFallback) != 0) list.Add("protected_process");
            if ((flags & AudioDiagnosticFlags.LoopbackSilentOrDrm) != 0) list.Add("loopback_silent_or_drm");
            if ((flags & AudioDiagnosticFlags.ShortPeriodDegraded) != 0) list.Add("short_period_degraded");
            return list.ToArray();
        }
        long now = Stopwatch.GetTimestamp();
        long ttl = ExclusiveFlagTtlSeconds * Stopwatch.Frequency;
        List<ProcessSnapshot> procs = [];
        foreach (var pair in Processes)
        {
            var state = pair.Value;
            lock (state.Sync)
            {
                List<SinkSnapshot> sinks = [];
                foreach (var s in state.Sinks)
                {
                    var sf = s.Value.Flags;
                    if ((sf & AudioDiagnosticFlags.DeviceInExclusiveUse) != 0 && now - s.Value.UpdatedTick > ttl)
                        sf &= ~AudioDiagnosticFlags.DeviceInExclusiveUse;
                    if (sf != AudioDiagnosticFlags.None)
                        sinks.Add(new(s.Key, FlagNames(sf), s.Value.PeriodStep, s.Value.LastHResult));
                }
                if (state.ProcessFlags != AudioDiagnosticFlags.None || sinks.Count > 0)
                    procs.Add(new(pair.Key, FlagNames(state.ProcessFlags), state.LastHResult, sinks.ToArray()));
            }
        }
        List<EndpointSnapshot> eps = [];
        foreach (var ep in EndpointExclusive)
        {
            lock (ep.Value)
            {
                if (ep.Value.Flags != AudioDiagnosticFlags.None && now - ep.Value.UpdatedTick <= ttl)
                    eps.Add(new(ep.Key, FlagNames(ep.Value.Flags), ep.Value.LastHResult));
            }
        }
        return new(procs.ToArray(), eps.ToArray());
    }

    internal static string FormatRuntimeSummary()
    {
        var sb = new StringBuilder();
        foreach (var pair in Processes)
        {
            var state = pair.Value;
            lock (state.Sync)
            {
                if (state.ProcessFlags == AudioDiagnosticFlags.None && state.Sinks.Count == 0) continue;
                sb.Append("PID ").Append(pair.Key).Append(": flags=").Append(state.ProcessFlags);
                if (state.LastHResult != 0) sb.Append(" hr=0x").Append(state.LastHResult.ToString("X8"));
                if (state.Sinks.Count > 0)
                {
                    sb.Append(" sinks=[");
                    bool first = true;
                    foreach (var s in state.Sinks)
                    {
                        if (!first) sb.Append(", ");
                        first = false;
                        sb.Append(s.Key).Append(':').Append(s.Value.Flags);
                        if (s.Value.PeriodStep > 0) sb.Append("(step=").Append(s.Value.PeriodStep).Append(')');
                    }
                    sb.Append(']');
                }
                sb.AppendLine();
            }
        }
        foreach (var ep in EndpointExclusive)
        {
            lock (ep.Value)
            {
                if (ep.Value.Flags == AudioDiagnosticFlags.None) continue;
                sb.Append("Endpoint ").Append(ep.Key).Append(": ").Append(ep.Value.Flags)
                  .Append(" hr=0x").AppendLine(ep.Value.LastHResult.ToString("X8"));
            }
        }
        string? captureSummary = LocalAppOutputMirrors.FormatCaptureTelemetrySummary();
        if (!string.IsNullOrEmpty(captureSummary))
            sb.Append(captureSummary);
        return sb.Length == 0 ? "(no active audio diagnostic warnings)" : sb.ToString();
    }

    internal static void ResetForTests()
    {
        Processes.Clear();
        EndpointExclusive.Clear();
    }

    private static void NotifyChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { ExceptionDiagnostics.RecordRateLimited("AudioDiagnostics.Notify", ex); }
    }
}
