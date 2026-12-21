using System.Diagnostics;
using System.Text.Json;

namespace SonicRoute.AndroidAudio;

internal sealed class MirrorRotation
{
    private (int Width, int Height, int Rotation) geometry;
    private int shownDirection;
    private long waitUntil;
    internal bool Waiting
    {
        get
        {
            lock (this) return Environment.TickCount64 < waitUntil && shownDirection != geometry.Width.CompareTo(geometry.Height);
        }
    }

    internal bool Change(JsonElement message, uint stream)
    {
        static int Read(JsonElement m, string key) => m.TryGetProperty(key, out var v) &&
            v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : -1;
        if (stream == 0 || Read(message, "streamId") != stream) return false;
        int w = Read(message, "displayWidth"), h = Read(message, "displayHeight"), r = Read(message, "rotation");
        if (w <= 0 || h <= 0 || r is not (0 or 90 or 180 or 270)) return false;
        lock (this)
        {
            if (geometry == (w, h, r)) return false;
            geometry = (w, h, r);
            // The two sockets may deliver an intermediate frame even after a rapid turn back.
            // Bound the guard for devices that keep the original encoded canvas (letterboxing).
            waitUntil = Environment.TickCount64 + 3500;
            return true;
        }
    }

    internal void Presented(int w, int h)
    {
        lock (this)
            shownDirection = w.CompareTo(h);
    }
}

// Compare positions on the phone's monotonic clock. The PC sample counter includes
// discarded audio, so subtract only samples still waiting in the playback ring.
internal sealed class MirrorAudioClock(uint stream, AndroidPcmSource source)
{
    private readonly long origin = source.SamplesWritten;
    private double offset;
    private int lastSign;

    internal double? Align(JsonElement reply, long presentedUs)
    {
        if (presentedUs <= 0 || source.SamplesConsumed == 0 ||
            !reply.TryGetProperty("audioId", out var id) || !id.TryGetUInt32(out uint current) || current != stream ||
            !reply.TryGetProperty("audioFrame", out var pos) || !pos.TryGetInt64(out long frames) || frames < 0 ||
            !reply.TryGetProperty("audioUs", out var end) || !end.TryGetInt64(out long stamp) || stamp <= 0)
            return null;
        long played = (source.SamplesWritten - origin - source.BufferedSamples) / AndroidPcmSource.Channels;
        double errorMs = (stamp - presentedUs) / 1000d + (played - frames) * 1000d / AndroidPcmSource.SampleRate;
        if (Math.Abs(errorMs) > 250) return null;
        int sign = Math.Abs(errorMs) < 18 ? 0 : Math.Sign(errorMs);
        if (sign != 0 && sign == lastSign) offset = Math.Clamp(offset + Math.Clamp(errorMs * .25, -6, 6), -12, 40);
        lastSign = sign;
        source.SetMirrorOffset(offset);
        return errorMs;
    }

    internal void Reset()
    {
        lastSign = 0;
        offset = 0;
        source.SetMirrorOffset(0);
    }
}

internal sealed class MirrorBacklog
{
    private long origin, lastPts, lastRequest;
    internal long LagUs { get; private set; }

    // Measure additional delay relative to the fastest arrival, without synchronizing clocks.
    internal bool Observe(long ptsUs, long arrivalUs, bool newSequence)
    {
        long delta = arrivalUs - ptsUs;
        if (newSequence || lastPts == 0 || ptsUs <= lastPts || delta < origin || delta - origin > 5_000_000)
            origin = delta;
        lastPts = ptsUs;
        LagUs = delta - origin;
        if (LagUs < 120_000 || arrivalUs - lastRequest < 1_000_000) return false;
        lastRequest = arrivalUs;
        return true;
    }

    internal static long NowUs => (long)(Stopwatch.GetTimestamp() * (1_000_000d / Stopwatch.Frequency));
}
