using System.Diagnostics;
using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Helpers;

internal sealed record MirrorObservation(MirrorStatusSnapshot? Status, long StartedQpc, long FinishedQpc);

internal sealed record MirrorSinkWindow(
    string Endpoint, long SubmittedEndpointFrames, double SubmittedFramesPerSecond,
    long OverflowFramesReported, long EmptyAfterStartEvents, long FramesInNonSilentSubmittedBlocks);

internal sealed record MirrorCounterWindow(
    string Phase, double DurationSeconds, double BoundaryTimingUncertaintyMs,
    long CapturePackets, long CapturedPcmFrames, double CapturedPcmFramesPerSecond,
    double CapturedPcmBytesPerSecond, long CaptureDiscontinuities,
    long? DispatchAllocatedBytes, IReadOnlyList<MirrorSinkWindow> Sinks, IReadOnlyList<string> MissingSinks);

internal static class MirrorTelemetry
{
    // CapturedPcm.FrameBytes in the Windows product: original 48k stereo PCM16 before endpoint conversion.
    private const int CaptureBytesPerFrame = 4;

    internal static async Task<MirrorObservation> ObserveAsync(
        SonicRouteControlClient control, int ownedPid, int sourcePid, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        var (status, _) = await control.TryGetMirrorStatusAsync(ownedPid, sourcePid, token).ConfigureAwait(false);
        return new(status, start, Stopwatch.GetTimestamp());
    }

    internal static MirrorCounterWindow? TryBuildWindow(
        string phase, MirrorObservation? begin, MirrorObservation? end, IReadOnlyList<string> requestedSinks, long frequency)
    {
        if (begin?.Status is not { Active: true } b || end?.Status is not { Active: true } e ||
            b.Pid <= 0 || b.Pid != e.Pid || frequency <= 0 ||
            begin.StartedQpc < 0 || begin.FinishedQpc < begin.StartedQpc ||
            end.StartedQpc < begin.FinishedQpc || end.FinishedQpc < end.StartedQpc ||
            b.FirstPacketMs is not { } first || !double.IsFinite(first) || first < 0 || e.FirstPacketMs != first ||
            !Delta(b.Packets, e.Packets, out long packets) ||
            !Delta(b.CapturedFrames, e.CapturedFrames, out long frames) ||
            !Delta(b.Discontinuities, e.Discontinuities, out long discontinuities))
            return null;

        // The remote counter reads happened within these same-host QPC brackets.
        // Endpoint timing uncertainty is reported, not attributed to any engine stage.
        double low = (end.StartedQpc - begin.FinishedQpc) / (double)frequency;
        double high = (end.FinishedQpc - begin.StartedQpc) / (double)frequency;
        if (low <= 0) return null;
        double seconds = (low + high) / 2;

        long? allocated = b.DispatchAllocatedBytes is { } ba && e.DispatchAllocatedBytes is { } ea &&
            Delta(ba, ea, out long deltaAllocated) ? deltaAllocated : null;

        var sinks = new List<MirrorSinkWindow>();
        var missing = new List<string>();
        foreach (string endpoint in requestedSinks.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var head = FindUnique(b, endpoint);
            var tail = FindUnique(e, endpoint);
            if (head == null || tail == null ||
                !Delta(head.SubmittedFrames, tail.SubmittedFrames, out long submitted) ||
                !Delta(head.OverflowFrames, tail.OverflowFrames, out long overflow) ||
                !Delta(head.EmptyAfterStart, tail.EmptyAfterStart, out long empty) ||
                !Delta(head.NonSilentPacketFrames, tail.NonSilentPacketFrames, out long signalFrames) ||
                signalFrames > submitted)
            {
                missing.Add(endpoint);
                continue;
            }
            sinks.Add(new(endpoint, submitted, submitted / seconds, overflow, empty, signalFrames));
        }

        return new(phase, seconds, (high - low) * 500, packets, frames, frames / seconds,
            frames * (double)CaptureBytesPerFrame / seconds, discontinuities, allocated, sinks, missing);
    }

    internal static void AppendRouteLandmarks(MirrorStatusSnapshot status, List<LatencyStageBreakdown> stages)
    {
        if (!status.Active || status.Packets <= 0) return;
        AddPoint("Route start to first capture callback", status.StartToFirstPacketMs,
            "Product StartToFirstPacketMs; startup-to-first-callback, not steady-state capture delivery latency.");
        AddPoint("Route creation to first capture callback", status.FirstPacketMs,
            "Route-relative Stopwatch; same route epoch as render first signal below, but no per-packet correlation.");
        if (FiniteMeasurement(status.P99DispatchMs) is { } p99)
            stages.Add(new() {
                StageName = "Dispatch callback P99 (rolling product window)",
                Method = LatencyMeasurementMethod.InProcessTimestamp,
                P99Ms = p99,
                Notes = "Callback entry through queue handoff, up to the last 1024 capture packets; may cover multiple sink configurations. Excludes the wait for capture delivery, render commit and playout."
            });
        foreach (var sink in status.Sinks)
        {
            string label = sink.Endpoint.Length > 20 ? "..." + sink.Endpoint[^16..] : sink.Endpoint;
            AddPoint($"Route creation to first non-silent render commit ({label})", sink.FirstSignalMs,
                "Same route-relative Stopwatch epoch as first capture callback. First non-silent block submitted to WASAPI, not speaker playout or a matched capture packet.");
        }
        return;

        void AddPoint(string name, double? value, string notes)
        {
            // A single observed landmark is not a distribution. The report's median/mean slots hold this one value for compatibility.
            if (FiniteMeasurement(value) is { } point)
                stages.Add(new() {
                    StageName = name,
                    Method = LatencyMeasurementMethod.InProcessTimestamp,
                    MedianMs = point,
                    MeanMs = point,
                    Notes = notes
                });
        }
    }

    private static double? FiniteMeasurement(double? value) =>
        value is { } number && double.IsFinite(number) && number >= 0 ? number : null;

    internal static bool ConfirmsSinks(MirrorStatusSnapshot? snapshot, IEnumerable<string> ids)
    {
        var requested = ids.ToArray();
        return snapshot is { Active: true, Packets: > 0, CapturedFrames: > 0 } && requested.Length > 0 &&
            requested.Length == snapshot.Sinks.Count && requested.All(id =>
                FindUnique(snapshot, id) is { SubmittedFrames: > 0, NonSilentPacketFrames: > 0 });
    }

    private static MirrorSinkStatusSnapshot? FindUnique(MirrorStatusSnapshot snapshot, string endpoint)
    {
        var matches = snapshot.Sinks.Where(s => string.Equals(s.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static bool Delta(long before, long after, out long value)
    {
        value = 0;
        if (before < 0 || after < before) return false;
        value = after - before;
        return true;
    }
}
