using System.Text.Json;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed record PluginTarget(string Label, string? Key, string? Edge);
internal sealed record PluginEffect(string Id, string? Target, string? Edge, int Order, bool Bypass,
    Dictionary<string, string> Parameters);
internal sealed record PluginDspInfo(PluginEffect State, PluginField[] Fields, bool Fault, bool Curve,
    int LatencyFrames, long Frames, double LastMs, string? Reason = null);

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
                (!PluginDsp.IsCaptureTarget(next.Target) || Manifest.Grants.Contains("audio.capture")) &&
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
    internal List<PluginTarget> Targets(bool microphone = false)
    {
        var config = Config;
        var render = ProductAudio.Devices(Flow.Render);
        var capture = microphone ? ProductAudio.Devices(Flow.Capture) : [];
        PluginDisplay.RememberDevices(render, microphone ? capture : null);
        var outputNames = render.ToDictionary(d => d.Id, d => ProductAudio.DeviceName(config, d.Id, d.Name), StringComparer.OrdinalIgnoreCase);
        string EdgeLabel(string output) => Core.AudioService.IsSystemDefault(output)
            ? ProductAudio.SystemDefaultName(config, Flow.Render)
            : outputNames.GetValueOrDefault(output) ?? ProductAudio.DeviceName(config, output,
                IsSink(output) && Nodes("audio_sink").FirstOrDefault(n => n.Slot.Address(n.Node) == output) is { Node: not null } sink
                    ? sink.Node.Label : output);

        List<PluginTarget> items = [new("—", null, null)];
        foreach (var endpoint in render)
            items.Add(new(ProductAudio.DeviceName(config, endpoint.Id, endpoint.Name), "device:" + endpoint.Id, null));
        foreach (var endpoint in capture)
            items.Add(new(ProductAudio.DeviceName(config, endpoint.Id, endpoint.Name), "capture:" + endpoint.Id, null));
        foreach (var group in _audio.Groups.All)
        {
            items.Add(new(_audio.Groups.Label(group), group.Target, null));
            foreach (var output in AudioGroups.OutputSet(group))
                items.Add(new($"{_audio.Groups.Label(group)} → {EdgeLabel(output)}", group.Target, output));
        }
        foreach (var app in _audio.Apps(true))
        {
            var key = _audio.Groups.Key(app);
#if SONICROUTE_PHONE
            if (key == null && app.IsExternal) key = PluginExternal.SourceKey(app);
#endif
            if (key == null) continue;
            string appLabel = Core.AppDisplayName.Get(app, config);
            items.Add(new(appLabel, key, null));
            foreach (var output in _audio.GetSelectedOutputs(app))
                items.Add(new($"{appLabel} → {EdgeLabel(output)}", key, output));
        }
        return items;
    }

    internal async Task<string> DspAsync(PluginSlot slot, PluginSession session, PluginFrame request, CancellationToken token)
    {
        bool CurrentSession() => !token.IsCancellationRequested && slot.Session == session && session.Online;
        if (!CurrentSession()) return "error: denied";
        if (request.Type is "dsp.presets" or "dsp.preset.save" or "dsp.preset.load" or "dsp.preset.delete")
        {
            bool read = request.Type == "dsp.presets";
            if (!slot.Manifest.Grants.Contains(read ? "control.read" : "control.write")) return "error: denied";
            string presetResult = "error: unavailable";
            await ManageAsync(() =>
            {
                if (!CurrentSession()) return Task.CompletedTask;
                if (read) presetResult = JsonSerializer.Serialize(Presets(), PluginJson.Default.PluginPresetArray);
                else
                {
                    PluginManifest.Check(PluginManifest.Label(request.Value));
                    if (request.Type == "dsp.preset.save") SavePreset(request.Value!);
                    else if (request.Type == "dsp.preset.delete") SavePreset(request.Value!, remove: true);
                    else RestorePreset(request.Value!);
                    presetResult = "true";
                }
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            return presetResult;
        }
        if (slot.Manifest.Runtime != "hybrid" || request.Node != null &&
            !slot.Manifest.Nodes.Any(n => n.Kind == "audio_dsp" && n.Id == request.Node)) return "error: denied";
        bool mic = slot.Manifest.Grants.Contains("audio.capture");
        string? instance = request.Stream;
        if (instance != null && (!PluginManifest.Identifier(instance) || instance == slot.Manifest.Id)) return "error: invalid_instance";
        if (request.Type == "dsp.instances")
            return JsonSerializer.Serialize(slot.State.Instances ?? [], PluginJson.Default.PluginEffectArray);
        if (request.Type == "dsp.targets")
            return slot.Manifest.Grants.Contains("control.read")
                ? JsonSerializer.Serialize(Targets(mic).ToArray(), PluginJson.Default.PluginTargetArray) : "error: denied";
        if (request.Type == "dsp.reset")
        {
            if (slot.Instance(instance) is not { } target) return "error: unavailable";
            await Task.Run(target.Reset, token).WaitAsync(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
            return "true";
        }
        if (request.Type == "dsp.telemetry" || request.Type == "dsp.curve" && request.Ui != null)
        {
            if (slot.Instance(instance) is not { } source) return "error: unavailable";
            return await Task.Run(() => source.Readback(request.Type == "dsp.curve", request.Ui?.Int("count", 128) ?? 128), token)
                .WaitAsync(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
        }
        if (request.Type == "dsp.curve")
        {
            var preview = slot.Instance(instance)?.Preview;
            if (preview == null) return "error: unavailable";
            var samples = await preview.Value.WaitAsync(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
            return JsonSerializer.Serialize(samples, PluginJson.Default.SingleArray);
        }
        string result = "error: unavailable";
        await ManageAsync(() =>
        {
            if (!CurrentSession() || slot.Dsp is not { } dsp) return Task.CompletedTask;
            if (request.Type == "dsp.remove")
            {
                PluginManifest.Check(instance != null && slot.Instance(instance) != null);
                slot.UpdateInstance(instance, null);
                result = "true";
                return Task.CompletedTask;
            }
            var prior = slot.Instance(instance);
            PluginManifest.Check(prior != null || request.Type == "dsp.set");
            var state = slot.Snapshot();
            if (instance != null)
            {
                var stored = slot.State.Instances?.FirstOrDefault(x => x.Id == instance);
                state = stored == null ? state with { Id = instance, Target = null, Edge = null } :
                    stored with { Parameters = dsp.Fields.Select((f,i) => (f.Key, V: prior!.Display(i))).ToDictionary(x => x.Key, x => x.V) };
            }
            if (request.Type == "dsp.automate")
                prior!.Automate(request.Ui?.Deserialize(PluginJson.Default.PluginEnvelopeArray) ?? throw new InvalidDataException());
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
                            Targets(mic).Any(t => t.Key == next.Target && t.Edge == next.Edge));
                }
                if (request.Parameters != null)
                    foreach (var p in request.Parameters) next.Parameters[p.Key] = p.Value;
                token.ThrowIfCancellationRequested();
                if (instance != null)
                {
                    PluginManifest.Check(next.Parameters.Count == dsp.Fields.Length &&
                        next.Parameters.All(p => dsp.Fields.Any(f => f.Key == p.Key && f.Accepts(p.Value))));
                    slot.UpdateInstance(instance, next);
                }
                else
                {
                    slot.SetEffect(next);
                    if (state.Order != next.Order) RefreshEffects();
                }
                state = next;
            }
            dsp = slot.Instance(instance)!;
            result = JsonSerializer.Serialize(new PluginDspInfo(state, dsp.Fields, dsp.Bypassed,
                dsp.Preview != null, dsp.Latency, dsp.Frames, dsp.LastMs, dsp.FaultReason), PluginJson.Default.PluginDspInfo);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return result;
    }
}
