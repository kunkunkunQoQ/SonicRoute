using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed class PluginLevel
{
    private readonly PluginSlot _slot;
    private readonly string _id;
    internal volatile float Gain;

    internal PluginLevel(PluginSlot slot, string id)
    {
        _slot = slot;
        _id = id;
        Update(slot.State.Outputs.GetValueOrDefault(id, MirrorGainState.Default));
    }

    private void Update(MirrorGainState state) => Gain = state.Muted ? 0 : state.VolumePercent / 100f;

    internal VolumeState Volume(int? level = null, bool? mute = null, int delta = 0, bool toggle = false)
    {
        lock (_slot.State)
        {
            var outputs = _slot.State.Outputs;
            var state = outputs.GetValueOrDefault(_id, MirrorGainState.Default);
            var next = state.WithChange(level ?? state.VolumePercent + delta, mute, toggle, 100);
            if (next != state)
            {
                outputs[_id] = next;
                try { _slot.Save(); }
                catch { outputs[_id] = state; throw; }
                Update(next);
            }
            return new(next.VolumePercent, next.Muted, 1);
        }
    }
}

internal sealed record PluginStreamMeta(string Source, string Kind, string? Label = null, string? Group = null, bool Dry = false);

internal sealed class PluginSink : IDisposable
{
    private readonly PluginSession _session;
    private readonly PluginLevel? _level;
    private readonly string _stream = Guid.NewGuid().ToString("N");
    private readonly PluginRing _ring;
    internal volatile float Gain = 1;
    internal bool Dry => _ring.Dry;
    internal bool Raw { get; init; }
    internal bool ReportHealth { get; init; }
    private string? _state;
    internal void Report(string state, int retries)
    {
        if (Interlocked.Exchange(ref _state, state) == state) return;
        _ring.CaptureState = state;
        _ring.Retries = retries;
        if (ReportHealth && Online)
            _session.Send(new("audio.health", Node: _ring.Node, Stream: _stream, Value: state,
                Text: retries.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }
    internal bool Online => _session.Online;
    private float LevelGain => _level?.Gain ?? 1f;
    internal PluginSink(string id, PluginStreamMeta? meta = null, bool allowInternal = false)
    {
        var (slot, node) = PluginHost.Current!.Nodes("audio_sink")
            .First(n => (allowInternal || !n.Node.Internal) && n.Slot.Address(n.Node) == id);
        if (!node.Internal) _level = slot.Levels[id];
        _session = slot.Session ?? throw new IOException();
        var effectiveMeta = (meta ?? new PluginStreamMeta(id, "unknown")) with { Dry = node.PreFader };
        _ring = _session.Open(node.Id, _stream, effectiveMeta, allowDryToggle: node.PreFader);
        if (!Online) { Dispose(); throw new IOException(); }
    }

    internal void Write(CapturedPcm samples) => _ring.Write(samples.Span, samples.Silent ? 0 : Dry ? 1 : Gain * LevelGain, samples.Silent);
    internal void Write(ReadOnlySpan<float> samples) => _ring.Write(samples, Dry ? 1 : Gain * LevelGain);
    public void Dispose() => _session.Close(_stream);
}

internal static class PluginEffects
{
    internal static bool MatchesSource(PluginDsp[]? effects, string? key, string? group)
    {
        if (effects is not { Length: > 0 }) return false;
        foreach (var dsp in effects)
            if (dsp.Matches(key, group, null)) return true;
        return false;
    }

    internal static bool MatchesEdge(PluginDsp[]? effects, string? key, string? group, string? edge)
    {
        if (effects is not { Length: > 0 } || edge == null) return false;
        foreach (var dsp in effects)
            if (dsp.Matches(key, group, edge)) return true;
        return false;
    }

    internal static int Delay(PluginDsp[]? effects, string? key, string? group, string edge)
    {
        int frames = 0;
        if (effects != null)
            foreach (var dsp in effects)
                if (dsp.Matches(key, group, edge)) frames += dsp.Latency;
        return frames;
    }

    // The app and group slots operate on the original capture, before fan-out.
    // Only a divergent wet edge rents a private packet so other sinks stay dry.
    internal static CapturedPcm Apply(PluginDsp[]? effects, string? key, string? group, string? edge,
        long stream, CapturedPcm packet, ref CapturedPcmPool? pool)
    {
        if (packet.Silent || effects == null) return packet;
        CapturedPcm output = packet;
        foreach (var effect in effects)
        {
            if (!effect.Matches(key, group, edge)) continue;
            if (edge != null && output == packet)
            {
                output = (pool ??= new()).Rent(packet.Frames, packet.Timing, false);
                packet.Span.CopyTo(output.Samples);
            }
            effect.Apply(output.Samples.AsSpan(0, packet.SampleCount), stream);
        }
        return output;
    }
}
