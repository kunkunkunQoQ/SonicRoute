using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed record PluginEnvelope(string Key, int[][] Points, bool Loop = false)
{
    internal bool Valid() => PluginManifest.Identifier(Key) && Points is { Length: >= 2 and <= 4096 } &&
        Points.All(p => p is [>= 0 and <= 86400000, _]) && Points[0][0] == 0 &&
        Points.Zip(Points.Skip(1)).All(pair => pair.First[0] < pair.Second[0]);
}

internal sealed unsafe partial class PluginDsp
{
    private volatile Lane[] _envelopes = [];
    private sealed record Lane(int Index, PluginEnvelope Envelope, long Start)
    {
        internal int Evaluate(long now)
        {
            double ms = Math.Max(0, now - Start) * 1000d / Stopwatch.Frequency;
            var points = Envelope.Points;
            if (Envelope.Loop) ms %= points[^1][0];
            else if (ms >= points[^1][0]) return points[^1][1];
            int lo = 0, hi = points.Length - 1;
            while (hi > lo + 1)
            {
                int mid = (lo + hi) / 2;
                if (points[mid][0] > ms) hi = mid; else lo = mid;
            }
            var a = points[lo];
            var b = points[hi];
            return (int)Math.Round(a[1] + (ms - a[0]) / (b[0] - a[0]) * ((double)b[1] - a[1]));
        }
    }

    internal void Automate(PluginEnvelope[] lanes)
    {
        PluginManifest.Check(lanes.Length <= Fields.Length);
        long start = Stopwatch.GetTimestamp();
        var seen = new HashSet<int>();
        _envelopes = lanes.Select(l =>
        {
            PluginManifest.Check(l != null && l.Valid());
            int i = Array.FindIndex(Fields, f => f.Key == l.Key && f.Type == "int");
            PluginManifest.Check(i >= 0 && seen.Add(i) && l.Points.All(p =>
                p[1] >= (Fields[i].Min ?? 0) && p[1] <= (Fields[i].Max ?? 100)));
            return new Lane(i, l, start);
        }).ToArray();
    }

    // Readbacks are requested off the audio thread. The same guard bounds slow DLLs.
    internal string Readback(bool curve, int count)
    {
        var values = (int[])_values.Clone();
        long now = Stopwatch.GetTimestamp();
        foreach (var lane in _envelopes) values[lane.Index] = lane.Evaluate(now);
        if (curve)
        {
            PluginManifest.Check(_curve != null && count is >= 2 and <= 4096);
            return JsonSerializer.Serialize(SampleCurve(values, count, false), PluginJson.Default.SingleArray);
        }
        if (!Enter()) return "error: bypassed";
        try
        {
            if (Interlocked.Exchange(ref _samplingTelemetry, 1) != 0) return "error: busy";
            try
            {
                if (_telemetry == null)
                    return JsonSerializer.Serialize(values, PluginJson.Default.Int32Array);
                byte[] bytes = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    int size;
                    fixed (byte* buffer = bytes) size = _telemetry(_instance, buffer, 65536);
                    PluginManifest.Check(size > 0 && size <= 65536);
                    return JsonElement.Parse(bytes.AsSpan(0, size)).GetRawText();
                }
                catch (Exception e) when (e is not InvalidDataException)
                {
                    FaultReason = "exception";
                    Volatile.Write(ref _bypass, 1);
                    return "error: exception";
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            }
            finally { Volatile.Write(ref _samplingTelemetry, 0); }
        }
        finally { Interlocked.Decrement(ref _active); }
    }
}
