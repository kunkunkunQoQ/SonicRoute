using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed record PluginTarget(string Label, string? Key, string? Edge);
internal sealed record PluginEffect(string Id, string? Target, string? Edge, int Order, bool Bypass,
    Dictionary<string, string> Parameters);
internal sealed record PluginDspInfo(PluginEffect State, PluginField[] Fields, bool Fault, bool Curve,
    int LatencyFrames, long Frames, double LastMs);

internal sealed partial class PluginSlot
{
    internal PluginEffect Snapshot()
    {
        var dsp = Dsp ?? throw new InvalidOperationException();
        return new(Manifest.Id, State.Target, State.Edge, State.DspOrder, State.DspBypass,
            dsp.Fields.Select((f, i) => (f.Key, Value: dsp.Display(i))).ToDictionary(p => p.Key, p => p.Value));
    }

    internal void SetEffect(PluginEffect next)
    {
        lock (State)
        {
            var dsp = Dsp;
            PluginManifest.Check(next.Id == Manifest.Id && dsp != null && next.Order is >= -999 and <= 999 &&
                next.Parameters != null && next.Parameters.Count == dsp.Fields.Length &&
                next.Parameters.All(p => dsp.Fields.Any(f => f.Key == p.Key && f.Accepts(p.Value))));
            bool parametersChanged = false;
            for (int i = 0; i < dsp.Fields.Length; i++)
                if (dsp.Display(i) != next.Parameters[dsp.Fields[i].Key]) { parametersChanged = true; break; }
            if (!parametersChanged && State.Target == next.Target && State.Edge == next.Edge &&
                State.DspBypass == next.Bypass && State.DspOrder == next.Order) return;
            var saved = State with { Approval = null, Target = next.Target, Edge = next.Edge, DspOrder = next.Order,
                DspBypass = next.Bypass, Parameters = next.Parameters };
            Files.Save(Manifest.Id, saved);
            State.Target = saved.Target;
            State.Edge = saved.Edge;
            State.DspOrder = saved.DspOrder;
            State.DspBypass = saved.DspBypass;
            State.Parameters = saved.Parameters;
            dsp.Bind(State);
            if (parametersChanged) dsp.Publish(saved.Parameters);
        }
    }
}

internal sealed partial class PluginHost
{
    internal List<PluginTarget> Targets()
    {
        List<PluginTarget> items = [new("—", null, null)];
        foreach (var group in _audio.Groups.All)
        {
            items.Add(new(_audio.Groups.Label(group), group.Target, null));
            foreach (var output in AudioGroups.OutputSet(group))
                items.Add(new($"{_audio.Groups.Label(group)} → {output}", group.Target, output));
        }
        foreach (var app in _audio.Apps(true))
        {
            var key = _audio.Groups.Key(app);
#if SONICROUTE_PHONE
            if (key == null && app.IsExternal) key = PluginExternal.SourceKey(app);
#endif
            if (key == null) continue;
            items.Add(new(app.Label, key, null));
            foreach (var output in _audio.GetSelectedOutputs(app))
                items.Add(new($"{app.Label} → {output}", key, output));
        }
        return items;
    }

    internal async Task<string> DspAsync(PluginSlot slot, PluginSession session, PluginFrame request, CancellationToken token)
    {
        bool CurrentSession() => !token.IsCancellationRequested && slot.Session == session && session.Online;
        if (slot.Manifest.Runtime != "hybrid" || !CurrentSession() || request.Node != null &&
            !slot.Manifest.Nodes.Any(n => n.Kind == "audio_dsp" && n.Id == request.Node)) return "error: denied";
        if (request.Type == "dsp.targets")
            return slot.Manifest.Grants.Contains("control.read")
                ? JsonSerializer.Serialize(Targets().ToArray(), PluginJson.Default.PluginTargetArray) : "error: denied";
        if (request.Type == "dsp.curve")
        {
            var preview = slot.Dsp?.Preview;
            if (preview == null) return "error: unavailable";
            var samples = await preview.Value.WaitAsync(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
            return JsonSerializer.Serialize(samples, PluginJson.Default.SingleArray);
        }
        string result = "error: unavailable";
        await ManageAsync(() =>
        {
            if (!CurrentSession() || slot.Dsp is not { } dsp) return Task.CompletedTask;
            var state = slot.Snapshot();
            if (request.Type == "dsp.set")
            {
                var next = state;
                if (request.Ui is { } patch)
                {
                    foreach (var p in patch.EnumerateObject())
                        next = p.Name switch
                        {
                            "order" => next with { Order = p.Value.GetInt32() },
                            "bypass" => next with { Bypass = p.Value.GetBoolean() },
                            "target" => next with { Target = p.Value.GetString() },
                            "edge" => next with { Edge = p.Value.GetString() },
                            _ => throw new InvalidDataException()
                        };
                    if (next.Target != state.Target && patch.Get("edge").ValueKind == JsonValueKind.Undefined)
                        next = next with { Edge = null };
                    if (next.Target != state.Target || next.Edge != state.Edge)
                        PluginManifest.Check(next.Target == null ? next.Edge == null :
                            Targets().Any(t => t.Key == next.Target && t.Edge == next.Edge));
                }
                if (request.Parameters != null)
                    foreach (var p in request.Parameters) next.Parameters[p.Key] = p.Value;
                token.ThrowIfCancellationRequested();
                slot.SetEffect(next);
                if (state.Order != next.Order) RefreshEffects();
                state = next;
            }
            result = JsonSerializer.Serialize(new PluginDspInfo(state, dsp.Fields, dsp.Bypassed,
                dsp.Preview != null, dsp.Latency, dsp.Frames, dsp.LastMs), PluginJson.Default.PluginDspInfo);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return result;
    }
}
